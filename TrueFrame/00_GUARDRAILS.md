# TrueFrame guardrails (max 35 lines; change only on "approve guardrails")
- Elevated does not mean the desktop user: check `PrivilegeService.Check` before any HKCU or per-user write or restore.
- A `Global\TrueFrame` mutex held by an elevated instance can throw for a standard user; handle this and release it before relaunch (P1.3) `(verify)`.
- Read audio effect properties through `IPolicyConfig` with the effects store flag, not the endpoint property store `(verify)`.
- Without NuGet, type-check against `System.Management` from the PowerShell release zip; this does not replace a Windows build.
