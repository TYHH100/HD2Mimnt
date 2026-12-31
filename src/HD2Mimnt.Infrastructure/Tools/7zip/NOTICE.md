# 7-Zip command line tools

- Windows `7za.exe`: version 26.04, x64, from the official 7-Zip Extra distribution.
  - Source: https://github.com/ip7z/7zip/releases/download/26.04/7z2604-extra.7z
  - License: see the unmodified `License.txt` in this directory.
  - SHA-256: `15D4C788C148E3677E2FC1C4A01F191FB6669EBA4F6ACF8A465F0F1A6F1E1260`.
- Linux `7zz`: version 26.04, x64, from the official 7-Zip for Linux distribution.
  - Source: https://github.com/ip7z/7zip/releases/download/26.04/7z2604-linux-x64.tar.xz
  - License: see the unmodified `License.linux.txt` in this directory (LGPL with unRAR restriction and BSD clauses).
  - SHA-256: `d1bc79f00e9815b24048ab167690bdd1dbc387de7dbc47e8d75d68689e49cf4f`.
- Project and source code: https://www.7-zip.org/ and https://github.com/ip7z/7zip

Only the platform-specific binary is copied to that platform's build and publish outputs, together with the matching license file and this notice. Used by mod creation to write 7z archives with LZMA2 solid compression; users do not need to install 7-Zip when the bundled tool is present. On Linux, `7zz`/`7z` found on `PATH` is used as a fallback if the bundled binary is missing.
