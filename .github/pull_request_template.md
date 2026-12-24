## Summary
-

## Safety Checklist
- [ ] `app.manifest` stays `asInvoker`
- [ ] Every Windows edit records pre-edit state in `RegistryBackupService`
- [ ] Handles `UnauthorizedAccessException` for Standard User Mode
- [ ] Zero unsigned ring-0 drivers / zero `WinRing0` / zero telemetry
- [ ] `dotnet build` and `dotnet test` pass on `win-x64`