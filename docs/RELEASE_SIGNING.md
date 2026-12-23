# ChargePilot Release Signing (`v0.3.0`)

Unsigned release candidates are written to
`artifacts\releases\<version>\unsigned\`. Signed releases are written
separately to `artifacts\releases\<version>\signed\` without mutating the
unsigned directory. No private key, PFX, password, or signing secret is ever
stored in this repository.

## Correct Signing Order (Signed-Payload Repackaging)

Because `ChargePilot-Setup-<version>.exe` embeds `ChargePilot.Setup.Payload.zip`,
signing only the outer setup executable would leave the installed `App` and
`Engine` binaries unsigned. `scripts\sign-release.ps1` therefore executes a
two-stage pipeline:

1. Verifies a usable code-signing certificate (EKU `1.3.6.1.5.5.7.3.3` with
   private key in `Cert:\CurrentUser\My`) and `signtool.exe` **before**
   mutating any output directory.
2. Copies `artifacts\publish\win-x64` to a temporary staging directory, signs
   `ChargePilot.App.exe`, `ChargePilot.Engine.exe`, and all `ChargePilot.*.dll`
   assemblies with SHA-256 + RFC 3161 HTTPS timestamp, and verifies every
   Authenticode signature against `project.json` `publisherIdentity.publisher`.
3. Refreshes `publish-manifest.json` (`signing.status = "signed-verified"` and
   updated file SHA-256 hashes).
4. Invokes `scripts\package-release.ps1 -SkipPublish` against the signed
   staging directory so BOTH `ChargePilot-Setup-<version>.exe` (embedded
   payload) and `ChargePilot-<version>-win-x64.zip` contain the already-signed
   binaries.
5. Signs and verifies `ChargePilot-Setup-<version>.exe` itself, and regenerates
   `SHA256SUMS.txt` under `artifacts\releases\<version>\signed\`.

## Repeatable Signing Commands

### Option A — Certificate Thumbprint (`Cert:\CurrentUser\My`)

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass `
  -File .\scripts\sign-release.ps1 `
  -PublishRoot .\artifacts\publish\win-x64 `
  -CertificateThumbprint '<thumbprint>' `
  -TimestampUrl 'https://timestamp.digicert.com'
```

### Option B — External Signing-Provider Configuration

Keep the JSON file outside the repository (no passwords, PFX paths, or secret
tokens are accepted):

```json
{
  "certificateThumbprint": "<certificate thumbprint>",
  "signtoolPath": "<optional full path to signtool.exe>",
  "timestampUrl": "https://timestamp.digicert.com"
}
```

*(Note: `thumbprint` is also accepted as a backwards-compatible alias for
`certificateThumbprint`.)*

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass `
  -File .\scripts\sign-release.ps1 `
  -PublishRoot .\artifacts\publish\win-x64 `
  -SigningProviderConfig 'C:\Secure\chargepilot-signing.json'
```

## Copying Signed Artifacts

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass `
  -File .\scripts\copy-release.ps1 -Channel signed
```

## Verification Requirements

- `TimestampUrl` MUST use `https://` (`https://timestamp.digicert.com` default).
- Every signed binary must report `Status = Valid` via
  `Get-AuthenticodeSignature` with a signer subject matching `Jabrane Merizak`.
- If no certificate is configured, `sign-release.ps1` fails closed and leaves
  `artifacts\releases\<version>\unsigned\` completely untouched.
