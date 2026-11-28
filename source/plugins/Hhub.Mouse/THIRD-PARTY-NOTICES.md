# Third-party notices

Hhub.Mouse 0.3.2 software is distributed under GNU GPL version 3 (GPL-3.0-only).
See LICENSE. The plugin release is accompanied by Hhub.Mouse-0.3.2-source.zip,
which contains the corresponding plugin source, build script, test source and
build inputs. This is a separate plugin; it does not link against the Hhub host.

The HID transport and Rapoo protocol implementation are adapted from the local
FerrisPulse source: src/Hardware/HidTransport.cs, RapooDeviceHelper.cs,
RapooDeviceHelper.Status.cs and RapooProtocol.cs. Attribution: FerrisPulse
authors and contributors, including lbyisme for VT3 / XY protocol contributions.
Upstream project: https://github.com/Ferris-echo/FerrisPulse .
FerrisPulse's GPL v3 text is reproduced as LICENSE. Changes in this plugin:
per-device targeting, short-lived bounded worker sessions, correlated register
responses, mandatory write readback, durable recovery data, standalone panel,
and the Hhub JSON Lines interface.

FerrisPulse documents that Rapoo status layouts and endpoint logic originate
from rapoo-tray, Copyright (c) 2026 Iris, MIT. The upstream notice and full MIT
text are preserved in licenses/rapoo-tray-MIT.md. This attribution does not
relicense FerrisPulse's other code as MIT.

No ClickSync, OpenMouse or InputLab implementation is incorporated in this
plugin. The host distribution's own license is not changed by this notice.

Additional register addresses and wire-format facts were checked against the
local ClickSync protocol reference. RapooSettings.cs is an independent C#
implementation; ClickSync JavaScript implementation code is not included.

assets/vt3s-max*.svg are original, body-only schematics drawn for Hhub and
distributed under the plugin software license. No promotional product poster
or photograph is included. The schematic does not claim the connected unit's color.

The self-contained executable includes the Microsoft .NET runtime. Its
LICENSE and THIRD-PARTY-NOTICES files from the exact restored runtime packs are
retained unaltered under licenses/microsoft.*. The accompanying source archive describes
how to reproduce the plugin with the .NET SDK.

The `Lab/Hhub.Mouse.Lab.csproj` development target shares the GPL-3.0-only
HID implementation and builds a framework-dependent plugin against the
versioned HHub Plugin SDK package. The Lab target requires the installed
.NET 11 runtime and a MinGW-w64 C++17 compiler to build the independent
battery executable. The four PNG illustrations under `Lab/assets` come
from Rapoo A HUB's VT3S MAX device resources and are used in the local Lab
preview. These vendor illustrations are separate from the original SVGs
and the plugin software license.
