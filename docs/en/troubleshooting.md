# Troubleshooting

| Symptom | Check |
| --- | --- |
| SDK not found or wrong version | Run `dotnet --version` in the repository. Install SDK 10.0.404 and check `global.json`. |
| Restore cannot find a package | Check network access and package sources, then restore before isolating the lab. Keep lock files unchanged. |
| Missing image or hash mismatch | Run `./setup/Import-Resources.ps1 -DesktopOnly` in PowerShell 7.5+. Restore the complete published asset tree if it differs. |
| Preview has no observations | Confirm that `--data` points to the synthetic journal directory, not its parent. The headless test uses an in-memory fixture and initially writes its journal during the test. |
| Window closed but collection continues | Closing the window and stopping collection are separate actions. Use the tray stop-and-exit action or the matching isolated CLI `runtime exit` and wait for confirmation. |
| Named object or TCP inspection access denied | Run tests in a normal isolated Windows account with the necessary local permissions. Restricted sandboxes can deny these operations. |
| Remote channel unavailable | Verify that it is configured, consented and supported in the selected mode. Do not treat an unconfigured channel as a network failure. |
| LAN delivery not established | The repository does not yet contain a fully validated independent deployment procedure. Review [Deployment status](deployment.md) and avoid using production endpoints as a test. |

For a defect report, describe the version, command, expected result and sanitized error. Never attach credentials, actual addresses, personal data or observation journals without authorization. Use [GitHub Issues](https://github.com/VanDmitry/Specula-public/issues).
