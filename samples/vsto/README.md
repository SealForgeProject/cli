# VSTO sample

`pack-vsto.ps1` packs a VSTO/ClickOnce publish or local install directory into a
`.vsto.zip` with forward-slash ZIP entry names. SealForge's VSTO bundle preflight
rejects backslash entry names, which Windows PowerShell 5.1 `Compress-Archive`
can write; prefer this script.

```powershell
powershell -NoProfile -File .\samples\vsto\pack-vsto.ps1 `
  -SourceDir .\sf-outlook-publish -OutFile .\artifacts\MyAddIn.vsto.zip
sealforge sign .\artifacts\MyAddIn.vsto.zip --in-place
```

The output file must be named `*.vsto.zip` and kept outside `SourceDir`. Sign
payload `.dll`/`.exe` files before packing: the VSTO job updates manifest hashes
from the final payload bytes and does not modify payload files.

See [VSTO / ClickOnce](../../docs/vsto.md) for bundle layout, permission
requirements, and an MSBuild publish target example.
