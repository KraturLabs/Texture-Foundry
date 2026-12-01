# Downloaded tools

This directory is intentionally excluded from Git except for this placement
guide. The current DAT builder expects the official Microsoft DirectXTex tool at:

```text
tools/texconv.exe
```

The project setup script can download and checksum the verified `may2026` x64
release automatically:

```powershell
.\scripts\setup.ps1 -Models current -DownloadTexconv
```

See the root [`README.md`](../README.md) for complete second-machine setup.
