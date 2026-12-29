# Third-Party Notices

EmberHUD's own source code is licensed under the [MIT License](LICENSE).

## PawnIO.Modules (`Assets/IntelMSR.bin`)

- Component: `Assets/IntelMSR.bin` (compiled from `IntelMSR.p`)
- Copyright: Copyright (C) 2025 namazso `<admin@namazso.eu>`
- Source: https://github.com/namazso/PawnIO.Modules
- License: GNU Lesser General Public License v2.1 or later (`LGPL-2.1-or-later`)

`IntelMSR.bin` is loaded only when a user has [PawnIO](https://pawnio.eu/) installed on an Intel CPU, to read thermal MSRs (`0x1A2`, `0x19C`, `0x1B1`).

In accordance with LGPL-2.1, EmberHUD checks for an external `IntelMSR.bin` in the same folder as `EmberHUD.exe` before using the embedded copy, so the module can be replaced at any time.

Full LGPL-2.1 license text: https://www.gnu.org/licenses/old-licenses/lgpl-2.1.html

## Dynamically Loaded System Libraries (Not Bundled)

- **PawnIO (`PawnIOLib.dll`)**: https://github.com/namazso/PawnIO (GPL-2.0-or-later with linking exception). Not bundled; loaded dynamically only if installed by the user.
- **NVIDIA Management Library (`nvml.dll`)**: Provided by the installed NVIDIA driver. Not bundled; loaded dynamically at runtime.
