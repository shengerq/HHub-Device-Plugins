#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <setupapi.h>
#include <cfgmgr32.h>
#include <bcrypt.h>
extern "C" {
#include <hidsdi.h>
#include <hidpi.h>
}
#include <cwchar>
#include <array>
#include <algorithm>
#include <string>
#include <vector>

namespace {
constexpr DWORD Unknown = 101;
constexpr DWORD FreshMs = 120000;
constexpr DWORD LinkProbeMs = 3000;
constexpr DWORD LastReading = 102;
constexpr DWORD Disconnected = 203;
using Target = std::array<UCHAR, 32>;
struct Sample { DWORD value; Target target; };
static_assert(sizeof(Sample) == 36);

struct Handle {
    HANDLE value = INVALID_HANDLE_VALUE;
    ~Handle() { if (value && value != INVALID_HANDLE_VALUE) CloseHandle(value); }
    explicit operator bool() const { return value && value != INVALID_HANDLE_VALUE; }
};

DWORD Decode(const unsigned char* report, DWORD size)
{
    if (size < 9 || report[0] != 7 || ((report[1] & 0xf0) != 0x10 && (report[1] & 0xf0) != 0x20)
        || report[2] >= 7 || (report[3] | report[4] << 8) < 50 || (report[5] | report[6] << 8) < 50
        || report[8] > 100) return Unknown;
    return report[8];
}

bool DescribeEndpoint(const wchar_t* path, USHORT& pid, HIDP_CAPS& caps)
{
    if (!wcsstr(path, L"vid_24ae")) return false;
    Handle endpoint{CreateFileW(path, 0, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_EXISTING, 0, nullptr)};
    if (!endpoint) return false;
    HIDD_ATTRIBUTES attributes{};
    attributes.Size = sizeof(attributes);
    if (!HidD_GetAttributes(endpoint.value, &attributes) || attributes.VendorID != 0x24ae
        || (attributes.ProductID != 0x1421 && attributes.ProductID != 0x4621)) return false;
    PHIDP_PREPARSED_DATA preparsed = nullptr;
    if (!HidD_GetPreparsedData(endpoint.value, &preparsed)) return false;
    const bool matched = HidP_GetCaps(preparsed, &caps) == HIDP_STATUS_SUCCESS
        && caps.UsagePage == 0xff00;
    HidD_FreePreparsedData(preparsed);
    pid = attributes.ProductID;
    return matched;
}

bool ReadTarget(DEVINST node, Target& target)
{
    for (int i = 0; i < 20; ++i) {
        wchar_t id[1024];
        if (CM_Get_Device_IDW(node, id, ARRAYSIZE(id), 0) != CR_SUCCESS) break;
        CharUpperBuffW(id, static_cast<DWORD>(wcslen(id)));
        if (wcsncmp(id, L"USB\\VID_24AE&PID_", 17) == 0 && !wcsstr(id, L"&MI_")) {
            char utf8[4096];
            const int size = WideCharToMultiByte(CP_UTF8, 0, id, -1, utf8, sizeof(utf8), nullptr, nullptr);
            if (size <= 1) return false;
            BCRYPT_ALG_HANDLE sha = nullptr;
            if (BCryptOpenAlgorithmProvider(&sha, BCRYPT_SHA256_ALGORITHM, nullptr, 0) != 0) return false;
            const auto status = BCryptHash(sha, nullptr, 0, reinterpret_cast<PUCHAR>(utf8), size - 1,
                                          target.data(), static_cast<ULONG>(target.size()));
            BCryptCloseAlgorithmProvider(sha, 0);
            return status == 0;
        }
        if (CM_Get_Parent(&node, node, 0) != CR_SUCCESS) break;
    }
    return false;
}

struct Endpoints {
    Target target{};
    USHORT pid = 0;
    DWORD reportSize = 0;
    std::wstring status, control, feature;
    bool ambiguousStatus = false, ambiguousControl = false, ambiguousFeature = false;
};

HANDLE OpenStatus(Endpoints& result)
{
    GUID hid;
    HidD_GetHidGuid(&hid);
    const auto devices = SetupDiGetClassDevsW(&hid, nullptr, nullptr, DIGCF_DEVICEINTERFACE | DIGCF_PRESENT);
    if (devices == INVALID_HANDLE_VALUE) return INVALID_HANDLE_VALUE;
    std::vector<Endpoints> targets;
    for (DWORD index = 0; ; ++index) {
        SP_DEVICE_INTERFACE_DATA entry{};
        entry.cbSize = sizeof(entry);
        if (!SetupDiEnumDeviceInterfaces(devices, nullptr, &hid, index, &entry)) break;
        DWORD bytes = 0;
        SetupDiGetDeviceInterfaceDetailW(devices, &entry, nullptr, 0, &bytes, nullptr);
        if (bytes < sizeof(SP_DEVICE_INTERFACE_DETAIL_DATA_W) || bytes > 65536) continue;
        std::vector<unsigned char> buffer(bytes);
        auto detail = reinterpret_cast<SP_DEVICE_INTERFACE_DETAIL_DATA_W*>(buffer.data());
        detail->cbSize = sizeof(*detail);
        SP_DEVINFO_DATA info{};
        info.cbSize = sizeof(info);
        USHORT pid = 0;
        HIDP_CAPS caps{};
        Target candidate{};
        if (!SetupDiGetDeviceInterfaceDetailW(devices, &entry, detail, bytes, nullptr, &info)
            || !DescribeEndpoint(detail->DevicePath, pid, caps)) continue;
        const bool status = caps.Usage == 2 && caps.InputReportByteLength >= 9 && caps.InputReportByteLength <= 65;
        const bool control = pid == 0x1421 && caps.Usage == 14 && caps.OutputReportByteLength == 33;
        const bool feature = pid == 0x1421 && caps.Usage == 15 && caps.FeatureReportByteLength == 33;
        if ((!status && !control && !feature) || !ReadTarget(info.DevInst, candidate)) continue;
        auto match = std::find_if(targets.begin(), targets.end(), [&](const auto& item) {
            return item.pid == pid && item.target == candidate;
        });
        if (match == targets.end()) {
            targets.emplace_back();
            match = targets.end() - 1;
            match->target = candidate;
            match->pid = pid;
        }
        if (status) {
            match->ambiguousStatus = !match->status.empty();
            match->status = detail->DevicePath;
            match->reportSize = caps.InputReportByteLength;
        }
        else if (control) {
            match->ambiguousControl = !match->control.empty();
            match->control = detail->DevicePath;
        }
        else {
            match->ambiguousFeature = !match->feature.empty();
            match->feature = detail->DevicePath;
        }
    }
    SetupDiDestroyDeviceInfoList(devices);
    const auto matched = std::find_if(targets.begin(), targets.end(), [](const auto& item) { return !item.status.empty(); });
    if (matched == targets.end() || matched->ambiguousStatus
        || std::any_of(matched + 1, targets.end(), [](const auto& item) { return !item.status.empty(); }))
        return INVALID_HANDLE_VALUE;
    result = std::move(*matched);
    return CreateFileW(result.status.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr,
                       OPEN_EXISTING, FILE_FLAG_OVERLAPPED, nullptr);
}

enum class Link { Unknown, Responsive, NoResponse };

Link ProbeReceiver(const Endpoints& endpoints)
{
    if (endpoints.control.empty() || endpoints.feature.empty() || endpoints.ambiguousControl || endpoints.ambiguousFeature)
        return Link::Unknown;
    std::wstring name = L"Local\\Hhub.Mouse.Hid.";
    constexpr wchar_t hex[] = L"0123456789ABCDEF";
    for (BYTE value : endpoints.target) {
        name += hex[value >> 4];
        name += hex[value & 0xf];
    }
    Handle mutex{CreateMutexW(nullptr, FALSE, name.c_str())};
    if (!mutex) return Link::Unknown;
    const DWORD locked = WaitForSingleObject(mutex.value, 0);
    if (locked != WAIT_OBJECT_0 && locked != WAIT_ABANDONED_0) return Link::Unknown;
    struct Release { HANDLE handle; ~Release() { ReleaseMutex(handle); } } release{mutex.value};

    Handle output{CreateFileW(endpoints.control.c_str(), GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE,
                              nullptr, OPEN_EXISTING, 0, nullptr)};
    Handle input{CreateFileW(endpoints.feature.c_str(), 0, FILE_SHARE_READ | FILE_SHARE_WRITE,
                             nullptr, OPEN_EXISTING, 0, nullptr)};
    if (!output || !input) return Link::Unknown;

    // A5 A4 reads the active onboard slot through the receiver. It does not change settings.
    unsigned char request[33]{6, 0xa5, 0xa4, 1, 0x0c, 1};
    if (!HidD_SetOutputReport(output.value, request, sizeof(request))) return Link::Unknown;
    bool noResponse = false;
    for (int attempt = 0; attempt < 6; ++attempt) {
        Sleep(attempt == 0 ? 12 : 20);
        unsigned char reply[33]{8};
        if (!HidD_GetFeature(input.value, reply, sizeof(reply))) continue;
        const unsigned char* body = reply + (reply[0] == 8 ? 1 : 0);
        if (body[0] == 1 && body[4] < 8 && ((body[1] == 0 && body[2] == 0 && body[3] == 0)
            || (body[1] == 0x0c && body[2] == 1 && body[3] == 1))) return Link::Responsive;
        if (body[0] == 2 && body[1] == 0 && body[2] == 0 && body[3] == 0 && body[4] == 0) noResponse = true;
    }
    return noResponse ? Link::NoResponse : Link::Unknown;
}

bool Publish(DWORD value, const Target& target = {})
{
    const Sample sample{value, target};
    DWORD written = 0;
    return WriteFile(GetStdHandle(STD_OUTPUT_HANDLE), &sample, sizeof(sample), &written, nullptr)
        && written == sizeof(sample);
}

DWORD LoadLast(const std::wstring& path, const Target& target)
{
    if (path.empty()) return Unknown;
    Handle file{CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_DELETE,
                           nullptr, OPEN_EXISTING, 0, nullptr)};
    Sample sample{};
    DWORD bytes = 0;
    return file && GetFileSize(file.value, nullptr) == sizeof(sample)
        && ReadFile(file.value, &sample, sizeof(sample), &bytes, nullptr)
        && bytes == sizeof(sample) && sample.target == target && sample.value <= 100 ? sample.value : Unknown;
}

void SaveLast(const std::wstring& path, DWORD percent, const Target& target)
{
    if (path.empty()) return;
    const auto temporary = path + L".tmp";
    const Sample sample{percent, target};
    bool saved = false;
    {
        Handle file{CreateFileW(temporary.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, 0, nullptr)};
        DWORD bytes = 0;
        saved = file && WriteFile(file.value, &sample, sizeof(sample), &bytes, nullptr) && bytes == sizeof(sample);
    }
    if (!saved || !MoveFileExW(temporary.c_str(), path.c_str(), MOVEFILE_REPLACE_EXISTING)) DeleteFileW(temporary.c_str());
}
}

int wmain(int argc, wchar_t** argv)
{
    if (argc != 2 && argc != 3) return 1;
    wchar_t* end = nullptr;
    const auto pid = wcstoul(argv[1], &end, 10);
    if (!pid || *end != L'\0') return 1;
    Handle parent{OpenProcess(SYNCHRONIZE, FALSE, pid)};
    Handle ready{CreateEventW(nullptr, TRUE, FALSE, nullptr)};
    if (!parent || !ready) return 1;
    const std::wstring cache = argc == 3 ? std::wstring(argv[2]) + L"\\tray-battery.sample" : L"";
    if (!Publish(Unknown)) return 1;
    while (WaitForSingleObject(parent.value, 0) == WAIT_TIMEOUT) {
        Endpoints endpoints;
        Handle status{OpenStatus(endpoints)};
        if (!status) { if (WaitForSingleObject(parent.value, 5000) != WAIT_TIMEOUT) break; continue; }
        DWORD previous = LoadLast(cache, endpoints.target);
        DWORD displayed = Unknown;
        ULONGLONG lastTelemetry = GetTickCount64();
        ULONGLONG lastResponsive = lastTelemetry;
        ULONGLONG nextProbe = lastTelemetry;
        unsigned misses = 0;
        bool receiverOffline = false;
        const bool wireless = endpoints.pid == 0x1421;
        auto setReading = [&](DWORD reading) {
            if (reading == displayed) return true;
            if (!Publish(reading, endpoints.target)) return false;
            displayed = reading;
            return true;
        };
        auto checkPresence = [&]() {
            const auto now = GetTickCount64();
            if (wireless && !receiverOffline && previous != Unknown && now >= nextProbe
                && now - lastTelemetry >= LinkProbeMs) {
                nextProbe = now + LinkProbeMs;
                switch (ProbeReceiver(endpoints)) {
                case Link::Responsive:
                    misses = 0;
                    lastResponsive = now;
                    if (displayed == Unknown && !setReading(LastReading + previous)) return false;
                    break;
                case Link::NoResponse:
                    if (++misses >= 2) {
                        receiverOffline = true;
                        return setReading(Disconnected);
                    }
                    break;
                case Link::Unknown:
                    break;
                }
            }
            if (wireless && !receiverOffline && now - lastResponsive >= FreshMs) return setReading(Unknown);
            if (displayed <= 100 && now - lastTelemetry >= FreshMs) return setReading(LastReading + previous);
            return true;
        };
        if (!wireless && previous != Unknown && !setReading(LastReading + previous)) return 0;
        bool disconnected = false;
        while (!disconnected) {
            unsigned char report[65]{};
            OVERLAPPED read{};
            read.hEvent = ready.value;
            ResetEvent(ready.value);
            DWORD size = 0;
            if (!ReadFile(status.value, report, endpoints.reportSize, &size, &read)) {
                if (GetLastError() != ERROR_IO_PENDING) break;
                const HANDLE events[] = {parent.value, ready.value};
                DWORD result;
                do {
                    result = WaitForMultipleObjects(2, events, FALSE, wireless ? 1000 : 5000);
                    if (result == WAIT_TIMEOUT && !checkPresence()) result = WAIT_FAILED;
                } while (result == WAIT_TIMEOUT);
                if (result != WAIT_OBJECT_0 + 1) {
                    CancelIoEx(status.value, &read);
                    GetOverlappedResult(status.value, &read, &size, TRUE);
                    return 0;
                }
                if (!GetOverlappedResult(status.value, &read, &size, FALSE)) break;
            }
            DWORD percent = Decode(report, size);
            if (!size) disconnected = true;
            if (percent != Unknown) {
                lastTelemetry = lastResponsive = GetTickCount64();
                misses = 0;
                receiverOffline = false;
                if (!setReading(percent)) return 0;
                if (percent != previous) SaveLast(cache, percent, endpoints.target);
                previous = percent;
            }
            else if (!checkPresence()) return 0;
        }
        if (!Publish(Unknown)) break;
        if (WaitForSingleObject(parent.value, 1000) != WAIT_TIMEOUT) break;
    }
    return 0;
}
