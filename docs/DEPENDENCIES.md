# Dependencies and notices

The exact dependency versions are recorded in the project lock files, `tools/awg-control/go.mod`, go.sum and `tools/c6/u07/requirements.txt`. Third-party license texts and notices are in [third-party](../third-party/SOURCES.md). Preserve the applicable notices when distributing binaries. Notices do not by themselves grant rights to distribute other materials.

| Component | Terms |
| --- | --- |
| .NET 10.0.15, Windows Desktop, Microsoft.Extensions, ProtectedData, ILLink and Test SDK | MIT and accompanying notices |
| SSH.NET 2026.0.1, BouncyCastle.Cryptography 2.7.0, Newtonsoft.Json 13.0.3 | MIT |
| SkiaSharp 3.119.0 and Win32 native assets | MIT, including third-party notices |
| Microsoft.Windows.SDK.NET.Ref 10.0.19041.57 | [Windows SDK terms](https://aka.ms/WinSDKLicenseURL) |
| WiX 4.0.6 | MS-RL, external build tool |
| xUnit 2.9.3, analyzers and runner | Apache-2.0. xunit.abstractions 2.0.3 also uses Apache-2.0. [Package information](https://www.nuget.org/packages/xunit.abstractions/2.0.3) |
| Go and golang.org/x | BSD-3-Clause, with the Go patent terms in go-PATENTS |
| amneziawg-go v3.1.20261116 | MIT, including the WireGuard LLC notice. Trace-Awg.ps1 modifies a local copy during the build. Preserve the notice and description of modifications. |
| google/btree and gVisor | Apache-2.0 |
| Wintun | MIT for the Go source module. Rights for separately distributed drivers require separate review. |
| Python laboratory packages | AsyncSSH EPL-2.0 or GPL-2.0-or-later, cryptography Apache-2.0 or BSD-3-Clause, cffi MIT-0, pycparser BSD-3-Clause, typing-extensions PSF-2.0 |

External programs, including Xray, AWG and VPN clients, have their own terms. Their distributions and profiles are not included in the source package.

## Distribution conditions

MIT and BSD components can be used alongside AGPL-3.0-only code when their required notices, conditions and warranty disclaimers are preserved. BSD also restricts endorsement using contributors' names without permission. For Apache-2.0 components, retain the license, applicable NOTICE information, attribution and notices of changes.

Third-party Go modules, libraries, build tools, drivers and Python packages are not bundled as source code in the archive. The AWG helper is built separately from source and dependencies pinned by go.sum. A binary distribution must make the corresponding source, modification script, versions and notices available as required. WiX is an external tool. The AsyncSSH helper runs as a separate process for laboratory tests. If incorporating it into a distributed product, review the selected EPL-2.0 or available secondary GPL terms and the integration.

### Windows SDK

The [Microsoft redistribution list](https://learn.microsoft.com/en-us/legal/windows-sdk/redist#microsoftwindowssdknetref) permits the listed Microsoft.Windows.SDK.NET.Ref files to be distributed unmodified with a program under the [SDK terms](https://aka.ms/WinSDKLicenseURL). In the engineering build, Microsoft.Windows.SDK.NET.dll and WinRT.Runtime.dll matched the lib/net8.0 files from package 10.0.19041.57. The Microsoft terms apply separately to those components.

Including them in an installer requires a valid license, applicable notices, protection of Microsoft's rights in recipient terms and compliance with other restrictions. Do not subject Microsoft source code to a source-disclosure or relicensing obligation. Before distributing an installer, assess those terms against the recipient's AGPL rights. The source release instead provides instructions for obtaining the SDK and packages independently.

### Graphics and fonts

The program uses fonts installed in Windows. Font files are not included in the source archive. [Separate terms](../ASSETS-LICENSE.md) cover the SPECULA name, logo, Pilot artwork and Iris icons. `setup/Resources.sha256` lists the 189 interface files and 40 Initium items used for a separate installer build. Only the interface resources are included in this source release.
