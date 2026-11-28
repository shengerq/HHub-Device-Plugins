using Hhub.Mouse;
using Hhub.Core;
using System.Text.Json;

int passed = 0;
void Check(bool condition, string name) { if (!condition) throw new Exception("FAIL: " + name); passed++; Console.WriteLine("PASS: " + name); }
void Reject(Action action, string name) { try { action(); } catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or InvalidDataException) { Check(true, name); return; } throw new Exception("FAIL: " + name); }
string temporary = Path.Combine(Path.GetTempPath(), "hhub-mouse-tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(temporary);
try
{
    var read = RapooProtocol.Read(8, 0x88, 12);
    Check(read.Length == 33 && read.Take(8).SequenceEqual(new byte[] { 6, 0xa5, 0xa4, 12, 0x88, 8, 0, 0 }), "read frame has one report ID and exact address/bank");
    var write = RapooProtocol.Write(8, 0x88, [0x20, 3]);
    Check(write.Take(10).SequenceEqual(new byte[] { 6, 0xa5, 0xa5, 2, 0x88, 8, 0, 0, 0x20, 3 }), "DPI write is little endian in the expected payload offset");
    Reject(() => RapooProtocol.Write(8, 1, new byte[26]), "oversized output cannot be silently truncated");
    Reject(() => RapooProtocol.Read(8, 1, 0), "zero length reads rejected");
    foreach (int hz in RapooProtocol.Rates) Check(RapooProtocol.DecodeRate(RapooProtocol.EncodeRate(hz)) == hz, "rate roundtrip " + hz);
    Check(RapooProtocol.DecodeRate(255) is null, "unknown rate stays unknown");
    Reject(() => RapooProtocol.EncodeRate(750), "non-discrete rate rejected");
    Check(RapooProtocol.Reply([1, 0x80, 8, 1, 0x82], 8, 0x80, 1)!.SequenceEqual(new byte[] { 0x82 }), "unprefixed Feature layout accepted");
    Check(RapooProtocol.Reply([8, 1, 0x80, 8, 1, 0x82], 8, 0x80, 1)![0] == 0x82, "prefixed Feature layout accepted");
    Check(RapooProtocol.Reply([1, 0, 0, 0, 0x21, 0x14], 0, 4, 2)!.SequenceEqual(new byte[] { 0x21, 0x14 }), "documented reserved-header reply reads model instead of requiring an invented address echo");
    Check(RapooProtocol.Reply([8, 1, 0, 0, 0, 0x82], 8, 0x80, 1)![0] == 0x82, "prefixed reserved-header firmware reply accepted");
    byte[] wiredReply = [1, 6, 0, 0, 0x21, 0x46];
    Check(RapooProtocol.Reply(wiredReply, 0, 4, 2, wired: true) is [0x21, 0x46]
        && !RapooProtocol.HasAddressEcho(wiredReply, wired: true), "wired reply uses the report ID header and requires a second read");
    Check(RapooProtocol.Reply(wiredReply, 0, 4, 2) is null, "wireless still requires its own header format");
    Check(!RapooProtocol.HasAddressEcho([1, 0, 0, 0, 0x82]) && RapooProtocol.HasAddressEcho([1, 0x80, 8, 1, 0x82]), "echo-less replies explicitly require serialized confirmation");
    Check(RapooProtocol.Reply([8, 2, 0x80, 8, 1, 0x82], 8, 0x80, 1) is null, "Busy is not success");
    Check(RapooProtocol.Reply([8, 1, 0x98, 8, 1, 0x82], 8, 0x80, 1) is null, "stale response for other address rejected");
    Check(RapooProtocol.Reply([8, 1, 0x80, 0, 1, 0x82], 8, 0x80, 1) is null, "wrong-bank response rejected");
    Check(RapooProtocol.Reply([8, 1, 0x80, 8, 1], 8, 0x80, 1) is null, "truncated response rejected");
    byte[] status = new byte[19]; status[0] = 7; status[1] = 0x20; status[3] = status[5] = 0x20; status[4] = status[6] = 3;
    status[8] = 0;
    Check(RapooProtocol.Status(status)?.Battery == 0, "zero battery is a valid reading");
    status[8] = 100; Check(RapooProtocol.Status(status)?.Battery == 100, "100 percent battery preserved");
    status[8] = 255; Check(RapooProtocol.Status(status)?.Battery is null, "invalid battery is not clamped or fabricated");
    Check(RapooProtocol.Status(status)?.Charging == false, "wired report does not imply charging");
    status[7] = 2; Check(RapooProtocol.Status(status)?.Charging == true, "explicit charging flag parsed");
    status[2] = 6; Check(RapooProtocol.Status(status)?.Stage == 7, "factory slot with seven DPI stages remains readable");
    status[2] = 7; Check(RapooProtocol.Status(status) is null, "invalid DPI stage rejected");
    Check(RapooProtocol.Status(status[..8]) is null, "truncated status header rejected");
    status[2]=0;status[8]=72;
    Check(RapooProtocol.Status(status[..9])?.Battery==72,"documented short status report preserves battery");
    var padded=new byte[65];status.CopyTo(padded,0);
    Check(RapooProtocol.Status(padded)?.Battery==72,"long HID status collection parses its verified header");

    HidEndpoint Endpoint(string physical, int usage, int input = 0, int output = 0, int feature = 0, int pid = 0x1421) =>
        new(physical + "/" + usage, physical + "&COL" + usage, physical, [physical], 0x24ae, pid, 0xff00, usage, input, output, feature, "VT3S MAX", "", 1);
    var a = new[] { Endpoint("A", 14, output: 33), Endpoint("A", 15, feature: 33), Endpoint("A", 2, input: 19) };
    var b = new[] { Endpoint("B", 14, output: 33), Endpoint("B", 15, feature: 33) };
    Check(Targets.Group([a[0], b[1]]).Length == 0, "sibling endpoints cannot mix across two physical devices");
    var groups = Targets.Group(a.Concat(b));
    Check(groups.Length == 2 && groups[0].Status is not null, "two identical models retain separate groups");
    var wired = b.Select(endpoint => endpoint with { Pid = 0x4621 });
    var connections = Targets.Group(a.Concat(wired));
    Check(connections.Single(device => device.Id == "A").Connection == "2.4"
        && connections.Single(device => device.Id == "B").Connection == "有线",
        "receiver PID 1421 and wired PID 4621 retain distinct physical IDs and connection labels");
    Check(Targets.Group(a.Select(e=>e.Usage==2?e with{InputLength=33}:e))[0].Status?.InputLength==33,"padded status input endpoint remains attached to its physical mouse");
    Reject(() => Targets.Select(groups, null), "multiple connections require explicit target");
    Check(Targets.Select(groups, "A").Id == "A", "explicit target selects only that instance");
    Check(Targets.Select(groups, "mouse-node", "B").Id == "B", "host mouse node resolves through its physical ancestor");
    Reject(() => Targets.Select(groups, "missing"), "disconnected target never falls back to another mouse");
    Check(Targets.Group(a.Select(e => e with { Pid = 0x144b })).Length == 0, "MAX MASTER is not silently treated as MAX");
    Check(Targets.Group(a.Select(e => e with { OutputLength = e.Usage == 14 ? 65 : e.OutputLength })).Length == 0, "unverified control length rejected");
    Check(Targets.Group(a.Concat([a[0] with { Path = "duplicate" }])).Length == 0, "ambiguous control endpoint rejected");

    var group = Targets.Group(a)[0];
    var failed = new WorkerReply(false, "fixture communication error", [group], null, [], Endpoints: a);
    var metadata = JsonSerializer.SerializeToElement(MouseSnapshot.Values(failed, "A", new Dictionary<string, string> { ["A"] = "我的鼠标" }), MouseJson.Wire);
    Check(metadata.GetProperty("devices").EnumerateArray().Any(d => d.GetProperty("name").GetString() == "我的鼠标" && d.GetProperty("image").GetString() == "assets/vt3s-max-white.svg"), "device name and body-only artwork survive control-read failure");
    Check(metadata.GetProperty("state").ValueKind == JsonValueKind.Null && metadata.GetProperty("devices").EnumerateArray().All(d => d.GetProperty("battery").ValueKind == JsonValueKind.Null), "identity metadata does not fabricate live battery or writable state");
    FakeTransport Fake() => new();
    MouseController Controller(FakeTransport fake, string name) => new(fake, group, ["HID\\mouse"], Path.Combine(temporary, name));
    var transport = Fake(); var controller = Controller(transport, "dpi");
    var batteryState=controller.ReadState();var sampledAt=DateTimeOffset.UtcNow;var sample=new StatusSample("A",sampledAt,0,false);
    Check(BatteryReadback.Apply(batteryState,sample,sampledAt).Battery==0,"continuous status sample retains genuine zero battery");
    Check(BatteryReadback.Apply(batteryState,sample with{DeviceId="B"},sampledAt).Battery is null,"status sample cannot cross physical devices");
    Check(BatteryReadback.Apply(batteryState,sample,sampledAt.AddSeconds(BatteryReadback.MaxAgeSeconds+1)).Battery is null,"expired passive sample is not refreshed by register polling");
    var batteryOnly = JsonSerializer.SerializeToElement(MouseSnapshot.Values(new(false, "设置读取超时", [group], null, []),
        "A", new Dictionary<string,string>(), sample: sample), MouseJson.Wire);
    Check(batteryOnly.GetProperty("devices")[0].GetProperty("battery").GetInt32() == 0 &&
        batteryOnly.GetProperty("batteryStatus").GetProperty("battery").GetInt32() == 0 &&
        batteryOnly.GetProperty("state").ValueKind == JsonValueKind.Null,
        "valid battery remains visible even when control settings cannot be read");
    var newer=batteryState with{Battery=73,BatteryCapturedAtUtc=sampledAt.AddSeconds(1)};
    Check(BatteryReadback.Apply(newer,sample,sampledAt.AddSeconds(2)).Battery==73,"older passive sample cannot overwrite newer telemetry");
    var before = controller.ReadState();
    Check(before.DpiX.SequenceEqual(new[] { 400, 800, 1600 }) && before.PollingRate == 1000 && before.Battery is null, "read state comes only from registers and actual telemetry");
    var result = controller.Execute(new("setDpi", "A", 1200, 1400, 2));
    Check(result.DpiX.SequenceEqual(new[] { 400, 1200, 1600 }) && result.DpiY.SequenceEqual(new[] { 400, 1400, 1600 }), "XY edit preserves every other DPI stage");
    Check(result.Stage == 2, "DPI edit confirms selected active stage");
    Check(File.Exists(controller.BackupPath), "original values saved before hardware writes");
    var backup = JsonSerializer.Deserialize<MouseBackup>(File.ReadAllText(controller.BackupPath), MouseJson.Wire)!;
    Check(backup.DpiX[1] == 800 && backup.Stage == 1 && backup.Performance.Count == 7, "backup contains real original state");
    string originalBackup = File.ReadAllText(controller.BackupPath);
    controller.Execute(new("setDpi", "A", 1500));
    Check(File.ReadAllText(controller.BackupPath) == originalBackup, "subsequent edits preserve the first backup");
    transport.Memory[(8, 0xe1)] = 4;
    result = controller.Execute(new("setPollingRate", "A", Hz: 4000));
    Check(result.PollingRate == 4000 && transport.Memory[(8, 0xe1)] == 4, "rate switches without replacing its valid stored performance mode");
    result = controller.Execute(new("restore", "A"));
    Check(result.DpiX.SequenceEqual(before.DpiX) && result.DpiY.SequenceEqual(before.DpiY) && result.Stage == before.Stage && result.PollingRate == before.PollingRate, "restore recovers the original tables, stage and polling mode");
    Check(File.Exists(controller.BackupPath), "recovery backup retained after restore");
    int writes = transport.Writes;
    Reject(() => controller.Execute(new("setPollingRate", "A", Hz: 750)), "controller rejects unsupported rate before write");
    Reject(() => controller.Execute(new("setDpi", "A", 0)), "controller rejects zero DPI before write");
    Reject(() => controller.Execute(new("setDpi", "A", 800, Stage: 6)), "nonexistent stage rejected");
    Check(transport.Writes == writes, "invalid commands perform no writes");
    var unknown = Fake(); unknown.Memory[(0, 4)] = 0x12;
    Reject(() => Controller(unknown, "unknown").Execute(new("setDpi", "A", 800)), "wrong model register blocks writes even with matching USB identity");
    Check(unknown.Writes == 0, "unknown model is strictly read-only");
    var partial = Fake(); partial.FailAddress = 0xc8;
    var partialController = Controller(partial, "partial");
    Reject(() => partialController.Execute(new("setDpi", "A", 1200, 1400)), "partial XY write is a failure");
    Check(File.Exists(partialController.BackupPath) && partial.Memory[(8, 0x88)] != transport.Memory[(8, 0x88)], "partial write retains original recovery data");
    var noBackup = Fake(); string denied = Path.Combine(temporary, "not-a-directory"); File.WriteAllText(denied, "file");
    Reject(() => new MouseController(noBackup, group, [], denied).Execute(new("setDpi", "A", 1200)), "backup storage failure prevents write");
    Check(noBackup.Writes == 0, "no writes without durable original values");
    var mismatch = Fake(); mismatch.CorruptAfterWrite = true;
    Reject(() => Controller(mismatch, "mismatch").Execute(new("setDpi", "A", 1200)), "final device mismatch cannot be reported as success");
    var missing = Fake(); missing.Memory[(8, 0x96)] = 255;
    Reject(() => Controller(missing, "bad-count").ReadState(), "invalid stage table rejected instead of creating defaults");
    var noOriginal = Fake();
    Reject(() => Controller(noOriginal, "missing-backup").Execute(new("restore", "A")), "restore cannot create a new pretend original backup");
    Check(noOriginal.Writes == 0, "missing recovery data performs no writes");
    var damaged = Fake(); var damagedController = Controller(damaged, "damaged-backup");
    damagedController.Execute(new("setDpi", "A", 1000));
    var damagedBackup = JsonSerializer.Deserialize<MouseBackup>(File.ReadAllText(damagedController.BackupPath), MouseJson.Wire)!;
    File.WriteAllText(damagedController.BackupPath, JsonSerializer.Serialize(damagedBackup with { Performance = new() { [0x40] = 1 } }, MouseJson.Wire));
    int beforeRestore = damaged.Writes;
    Reject(() => damagedController.Execute(new("restore", "A")), "malformed recovery registers are rejected before any restore write");
    Check(damaged.Writes == beforeRestore, "invalid restore does not partially touch DPI first");
    var sensor=Fake();sensor.Memory[(8,0xc3)]=0xa3;sensor.Memory[(8,0x81)]=3;sensor.Memory[(8,0x84)]=2;
    sensor.Memory[(8,0xd8)]=0;sensor.Memory[(8,0xd9)]=0;sensor.Memory[(8,0xda)]=0x5a;sensor.Memory[(8,0xdb)]=255;
    sensor.Memory[(8,0xc0)]=3;sensor.Memory[(8,0xc1)]=4;sensor.Memory[(8,0xc2)]=10;sensor.Memory[(8,0xc4)]=0;sensor.Memory[(8,0xc5)]=0;
    for(byte i=0;i<4;i++)sensor.Memory[(6,i)]=new byte[]{3,0,1,0}[i];
    var sensorController=Controller(sensor,"sensor");
    byte[] vendorDiy=[0x91,0x12,0x34,0x56];for(byte i=0;i<4;i++)sensor.Memory[(6,(byte)(0x34+i))]=vendorDiy[i];
    Check(sensorController.ReadState().Buttons["diy"]=="91123456","vendor DIY action remains a readable raw mapping instead of a communication error");
    sensorController.Execute(new("setButton","A",Values:JsonSerializer.SerializeToElement(new{button="diy",actionType="mouse",code=7})));
    sensorController.Execute(new("restore","A"));
    Check(sensor.Read(6,0x34,4).SequenceEqual(vendorDiy),"DIY replacement restores the complete original vendor action");
    WorkerRequest Setting(string key,object value)=>new("setSetting","A",Values:JsonSerializer.SerializeToElement(new{key,value}));
    var sensorState=sensorController.Execute(Setting("linearCorrection",true));
    Check(sensor.Memory[(8,0xc3)]==0xa2&&sensorState.Advanced["linearCorrection"].GetBoolean(),"linear correction preserves waveform and all reserved bits");
    sensorController.Execute(Setting("wirelessStrategy",1));sensorController.Execute(Setting("lowBatteryLed",true));
    Check(sensor.Memory[(8,0xd8)]==1&&sensor.Memory[(8,0xd9)]==1&&sensor.Memory[(8,0xda)]==0x5a,"low-battery and RF settings preserve neighbouring bytes in their shared block");
    sensorController.Execute(Setting("opticalHeight",1.7));sensorController.Execute(Setting("sensorAngle",-30));
    Check(sensor.Memory[(8,0x84)]==11&&sensor.Memory[(8,0xc4)]==unchecked((byte)-30),"LOD tenths and signed sensor angle encode exactly");
    int oldSensorWrites=sensor.Writes;Reject(()=>sensorController.Execute(Setting("opticalHeight",.75)),"invalid LOD step is rejected");
    Reject(()=>sensorController.Execute(Setting("keyScanningRate",3000)),"non-discrete key scanning rate rejected");
    Reject(()=>sensorController.Execute(Setting("sleepMinutes",1)),"sleep interval excludes the unsupported one-minute value");
    Check(sensor.Writes==oldSensorWrites,"invalid advanced settings perform no writes");
    var sleepOff = sensorController.Execute(Setting("sleepMinutes", 0));
    Check(sensor.Memory[(8,0xc2)] == 0xff && sleepOff.Advanced["sleepMinutes"].GetInt32() == 0,
        "VT3S MAX sleep-off uses the observed FF encoding and verifies the readback");
    var sleepOn = sensorController.Execute(Setting("sleepMinutes", 10));
    Check(sensor.Memory[(8,0xc2)] == 10 && sleepOn.Advanced["sleepMinutes"].GetInt32() == 10,
        "a timed interval can replace the disabled sleep state");
    var keyRequest=new WorkerRequest("setButton","A",Values:JsonSerializer.SerializeToElement(new{button="left",actionType="combination",code=7,modifiers=8}));
    sensorController.Execute(keyRequest);
    Check(sensor.Read(6,0,4).SequenceEqual(new byte[]{2,7,8,0}),"Win+D uses the confirmed modifier/key byte order and readback");
    var keyBaseline = sensorController.ReadState();
    var targetedKey = keyRequest with { ConfirmedState = keyBaseline, ExpectedSlot = 0,
        Values = JsonSerializer.SerializeToElement(new { button = "left", actionType = "mouse", code = 1 }) };
    int previousReads = sensor.Reads;
    var mapped = sensorController.Execute(targetedKey);
    Check(mapped.Buttons["left"] == "03000100" && sensor.Reads - previousReads < 10,
        "changing one button verifies it and its physical slot without a full settings read");
    int targetedWrites = sensor.Writes;
    Reject(() => sensorController.Execute(targetedKey), "a stale fast remapping request is rejected before writing");
    Check(sensor.Writes == targetedWrites, "stale mappings cannot overwrite newer values");
    Reject(()=>sensorController.Execute(new("setButton","A",Values:JsonSerializer.SerializeToElement(new{button="wheelUp",actionType="mouse",code=1}))),"unknown wheel mapping endpoint stays unwritable");
    sensorController.Execute(new("restore","A"));
    Check(sensor.Memory[(8,0xc3)]==0xa3&&sensor.Memory[(8,0xd8)]==0&&sensor.Memory[(8,0xd9)]==0&&sensor.Memory[(8,0xda)]==0x5a&&sensor.Read(6,0,4)[0]==3,"restore includes original advanced registers and button mappings");
    sensorController.Execute(Setting("linearCorrection",true));sensor.DropAddress=0xc3;
    Reject(()=>sensorController.Execute(new("restore","A")),"restore refuses success when an advanced register silently ignores its write");
    var tables=Fake();var tableController=Controller(tables,"tables");
    var tableState=tableController.Execute(new("setDpiTable","A",Values:JsonSerializer.SerializeToElement(new{tableX=new[]{800,1200},tableY=new[]{900,1400},stage=2})));
    Check(tableState.DpiX.Length==2&&tableState.DpiY[1]==1400&&tableState.Stage==2,"DPI table edits atomically validate the whole requested layout before applying");
    Check(tableController.Execute(new("restore","A")).DpiX.Length==3,"restoring a changed table restores original stage count too");
    var configuration = new MouseConfiguration("FPS · 低灵敏度训练", tableState.Id, tableState.ModelPid,
        tableState.Stage, tableState.DpiX, tableState.DpiY, 500);
    WorkerRequest ApplyConfiguration(MouseConfiguration saved) => new("applyConfiguration", "A",
        Values: JsonSerializer.SerializeToElement(saved, MouseJson.Wire));
    int writesBeforeInvalidConfiguration = tables.Writes;
    Reject(() => tableController.Execute(ApplyConfiguration(configuration with { DeviceId = "another mouse" })),
        "saved configuration cannot write to another mouse");
    Check(tables.Writes == writesBeforeInvalidConfiguration, "identity mismatch performs no writes");
    var configured = tableController.Execute(ApplyConfiguration(configuration));
    Check(configuration.Matches(configured), "named configuration is confirmed by DPI and polling rate readback");
    var preferences = new MousePreferences { Configurations = [configuration],
        SelectedConfigurations = new() { [configured.Id] = configuration.Name } };
    var reply = new WorkerReply(true, "", [group], configured, []);
    Check(Equals(MouseSnapshot.Values(reply, configured.Id, new Dictionary<string, string>(), preferences: preferences)
        ["activeConfiguration"], "配置 1 · Default"), "onboard slot is the active configuration");
    Check(Equals(MouseSnapshot.Values(reply with { State = configured with { Stage = 1 } }, configured.Id,
        new Dictionary<string, string>(), preferences: preferences)["activeConfiguration"], "配置 1 · Default"),
        "DPI change does not change the active onboard configuration");
    var slotted = Fake();
    foreach (var pair in slotted.Memory.Where(pair => pair.Key.Item1 == 8).ToArray())
        slotted.Memory[(12, pair.Key.Item2)] = pair.Value;
    var slottedController = Controller(slotted, "slots");
    var selectedSlot = slottedController.Execute(new("selectOnboardConfiguration", "A",
        Values: JsonSerializer.SerializeToElement(new { slot = 1 })));
    Check(selectedSlot.ActiveSlot == 1 && selectedSlot.Slots[1].Name == "Game", "switch verifies the active slot and reads that slot's registers");
    slottedController.Execute(new("setDpi", "A", 1200));
    Check(slotted.Memory[(8, 0x88)] != slotted.Memory[(12, 0x88)], "editing slot two does not modify slot one");
    var draft=JsonSerializer.SerializeToElement(new{draft=new{ id="m1",name="测试宏",repeat=2,steps=new[]{new{kind="down",key="KeyA",delayMs=40},new{kind="up",key="KeyA",delayMs=40}}}});
    Check(new MousePreferences().WithMacro(draft).Macros.Single().Steps.Length==2,"macro editing saves validated local draft without claiming hardware upload");

    var directory = new DirectoryInfo(AppContext.BaseDirectory);
    while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Hhub.Mouse.V1.csproj"))) directory = directory.Parent;
    string pluginDirectory = directory?.FullName ?? throw new IOException("cannot locate the mouse plugin source");
    string manifestPath = Path.Combine(pluginDirectory, "plugin.json");
    var manifest = JsonSerializer.Deserialize<PluginManifest>(File.ReadAllText(manifestPath), JsonFormat.Options)!;
    PluginCatalog.Validate(manifest);
    Check(manifest.SupportsCommandResults && manifest.Transport == "stdio-v1", "manifest passes actual Hhub host validation");
    Check(manifest.Page?.FullContent == true && manifest.UiAssembly is not null && !manifest.Commands.Any(c => c.Id == "openPanel"), "plugin declares an embedded content surface without a separate-panel command");
    Check(manifest.Navigation is null && !PluginPolicies.HasNavigation(manifest), "mouse device plugin has no sidebar entry");
    var actualDevice = new DeviceRecord("USB\\MOUSE", "HID-compliant mouse", "鼠标", "USB", "24AE", "1421", "") { MemberInstanceIds = ["HID\\COL03"] };
    var actualPlugin = new InstalledPlugin(manifest, pluginDirectory);
    var staticIdentity = DeviceMetadata.Resolve(actualPlugin, actualDevice, new Dictionary<string, JsonElement>(), false);
    Check(staticIdentity.Name == "雷柏 VT3S MAX" && staticIdentity.ImagePath is not null, "installed manifest maps product name and actual local image before the backend runs");
    Check(staticIdentity.Number?.Contains("24AE:1421", StringComparison.Ordinal) == true, "device summary includes actual vendor/product and instance numbering");
    Check(PluginPolicies.DevicePage([actualPlugin], actualDevice)?.Manifest.Id == "hhub.mouse", "clicking a supported device resolves its embedded settings page");
    Check(PluginPolicies.DevicePage([actualPlugin, actualPlugin with { Manifest = manifest with { Id = "another.mouse" } }], actualDevice) is null,
        "ambiguous device adapters retain a choice page instead of opening an arbitrary plugin");
    var deviceValues = new Dictionary<string, JsonElement> { ["devices"] = JsonSerializer.SerializeToElement(new[] { new { instanceId = "HID\\COL03", name = "我的鼠标", battery = 72, image = "../../private.png" } }) };
    var staleIdentity = DeviceMetadata.Resolve(actualPlugin, actualDevice, deviceValues, false);
    Check(staleIdentity.Name == "我的鼠标" && staleIdentity.Battery is null && staleIdentity.ImagePath is null, "group member names map without trusting stale battery or out-of-package images");
    Check(DeviceMetadata.Resolve(actualPlugin, actualDevice, deviceValues, true).Battery == 72, "fresh group member battery maps to the physical device row");
    if (args.Length == 1)
    {
        var package = PluginCatalog.ReadPackageManifest(Path.GetFullPath(args[0]));
        var installed = new PluginCatalog(new AppStorage(Path.Combine(temporary, "host"))).Install(Path.GetFullPath(args[0]));
        Check(package.Id == "hhub.mouse" && File.Exists(Path.Combine(installed.Directory, package.EntryPoint)), "real .hhub package installs through host catalog");
    }
    Console.WriteLine($"{passed} checks passed.");
}
finally { Directory.Delete(temporary, true); }

sealed class FakeTransport : IRapooTransport
{
    public readonly Dictionary<(byte, byte), byte> Memory = new();
    public int Writes;
    public int Reads;
    public byte? FailAddress;
    public byte? DropAddress;
    public bool CorruptAfterWrite;
    public FakeTransport()
    {
        Memory[(0, 4)] = 0x21; Memory[(0, 5)] = 0x14;
        Memory[(1, 0x0c)] = 0; Memory[(1, 0x0d)] = 0;
        for (int index = 0; index < 8; index++)
        {
            var name = System.Text.Encoding.UTF8.GetBytes(index switch { 0 => "Default", 1 => "Game", _ => "" });
            for (int offset = 0; offset < 16; offset++)
                Memory[((byte)(9 + 4 * index), (byte)(0xec + offset))] = offset < name.Length ? name[offset] : (byte)0;
        }
        Memory[(8, 0x96)] = 2; Memory[(8, 0x98)] = 0; Memory[(8, 0x80)] = 1;
        for (int i = 0; i < 3; i++)
        {
            var word = RapooProtocol.Words([new[] { 400, 800, 1600 }[i]]);
            foreach (int address in new[] { 0x88, 0xc8 }) { Memory[(8, (byte)(address + 2 * i))] = word[0]; Memory[(8, (byte)(address + 2 * i + 1))] = word[1]; }
        }
        foreach (int hz in RapooProtocol.Rates) Memory[(8, RapooProtocol.PerformanceAddress(hz))] = RapooProtocol.PerformanceCode(hz);
    }
    public byte[] Read(byte bank, byte address, int length)
    {
        Reads++;
        return Enumerable.Range(0, length).Select(i => Memory[(bank, (byte)(address + i))]).ToArray();
    }
    public void Write(byte bank, byte address, byte[] value)
    {
        Writes++;
        if (FailAddress == address) throw new IOException("fixture failed readback");
        if (DropAddress == address) return;
        for (int i = 0; i < value.Length; i++) Memory[(bank, (byte)(address + i))] = value[i];
        if (CorruptAfterWrite) { Memory[(8, 0x88)] ^= 1; CorruptAfterWrite = false; }
    }
    public byte[]? Telemetry() => null;
    public void Dispose() { }
}
