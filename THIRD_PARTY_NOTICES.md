# Third-Party Notices

AiroSharePlay incorporates or interoperates with the following open-source projects:

- **TwinDesk** (`https://github.com/InukaAsith/TwinDesk`) — Licensed under GNU General Public License v3.0 (GPL-3.0).  
  The AirPlay Screen Mirroring & Audio receiver, PlayFair session handling, mDNS advertisement, ALAC decoder, and WebCodecs viewer in `src/engines/airplay/` are adapted from TwinDesk's AirPlay implementation (which itself adapts **UxPlay**, GPL-3.0).

- **NekoDrop** (`https://github.com/zheznanohana/nekodrop`) — Licensed under GNU General Public License v2.0 / v3.0.  
  The built-in `AiroSharePlayService` (`src/AiroSharePlay.Service/`) and AirDrop engine (`src/engines/airdrop/`) are adapted from NekoDrop's open-source AWDL/Wi-Fi supervisor and Python AirDrop engine so AiroSharePlay runs standalone with zero external NekoDrop installation.

- **TAP-Windows NDIS6 (`tap0901` / `tapinstall.exe`)** (`https://github.com/OpenVPN/tap-windows6`) — Licensed under GNU General Public License v2.0 (GPL-2.0) and Microsoft WHCP signed.  
  Bundled in `runtime/tap/` so AiroSharePlay can provision its dedicated Concurrent Wi-Fi bridge adapter without requiring separate NekoDrop or OpenVPN installations.
