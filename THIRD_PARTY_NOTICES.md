# Third-Party Notices

AiroSharePlay incorporates or interoperates with the following open-source projects:

- **TwinDesk** (`https://github.com/InukaAsith/TwinDesk`) — Licensed under GNU General Public License v3.0 (GPL-3.0).  
  The AirPlay Screen Mirroring & Audio receiver, PlayFair session handling, mDNS advertisement, ALAC decoder, and WebCodecs viewer in `src/engines/airplay/` are adapted from TwinDesk's AirPlay implementation (which itself adapts **UxPlay**, GPL-3.0).

- **NekoDrop** (`https://github.com/zheznanohana/nekodrop`) — Licensed under GNU General Public License v2.0.  
  AiroSharePlay communicates out-of-process over the local named pipe (`\\.\pipe\nekodrop`) with `NekoDropService` and launches `airdrop/engine.py` for native Windows AWDL AirDrop discovery and file transfers.
