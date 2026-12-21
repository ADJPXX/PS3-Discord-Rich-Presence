# Change Report

## PS3 Discord Rich Presence · November 18, 2026

The project is now standardized on English across the README, WPF interface, status and error messages, source comments, regression-test text, and release workflow labels. The technical audit and change report also have English content and filenames.

## What changed

| Area | Change | Purpose |
| --- | --- | --- |
| Configuration model | Renamed the internal property from `Ip` to `Ps3Ip` and mapped it to the existing JSON key `Ip` with `JsonPropertyName`. | Makes the source property more specific while continuing to load existing `PS3config.json` files. |
| Startup preference service | Renamed `TaskVerification` to `ApplyStartupSetting`. | States the operation performed by the service. |
| User interface | Replaced the status dialog with an English WPF dashboard. Overview shows the current title, available temperatures, last check and independent PS3 and Discord states. Diagnostics shows the full report and can copy it to the clipboard. | Makes it clear whether the console responded and whether Discord accepted the activity. |
| Window layout | Connection cards sit side by side in a wide window and stack in a narrow one. The content scrolls while window controls remain accessible. | Keeps the dashboard usable on small displays and at higher display scaling. |
| Monitor controls | Edit configuration opens the existing JSON in Notepad. Reconnect in the dashboard and Reload configuration in the tray menu wait for the active worker to stop before applying the saved settings. | Lets users switch modes without starting overlapping monitors. |
| Dashboard visibility | The dashboard opens only when `hidetotray` is false. Tray mode also applies during setup, warnings and monitor errors. Existing files can use the legacy `MinimizeToTray` key. | Makes the configuration file the single control for dashboard visibility. |
| Status and diagnostics | Translated monitor, configuration, webMAN, IPC, image lookup, and startup errors to English. | Makes failures and recovery messages readable in one language. |
| Regression suite | Translated test fixture text and expected messages. Updated monitor tests for the webMAN response and Discord acknowledgement state records. | Keeps assertions aligned with user-visible English messages and the current status model. |
| Release workflow | Translated the GitHub Actions step names. | Keeps repository automation labels consistent with the project language. |
| README | Rewrote setup, configuration, status controls, troubleshooting, build, and release instructions in English. | Documents the current configuration fields and diagnostics, including the per-IP VPN routing case. |
| Audit documents | Renamed `AUDITORIA.md` to `AUDIT.md` and `RELATORIO-DE-MUDANCAS.md` to `CHANGE-REPORT.md`, then translated their contents. | Removes Portuguese document names and preserves the audit and implementation rationale in English. |

## Configuration compatibility

The public JSON key remains `Ip`; existing configuration files do not need to be renamed. The source model property is `Ps3Ip`. The other documented keys retain their existing names and defaults.

## Verification status

The tray visibility build passed all 111 tests discovered by `dotnet test .\PS3DiscordRichPresence.sln -c Release` on Windows. Configuration tests cover the legacy key, precedence and invalid input. The WPF lifetime test checks that a startup warning leaves the dashboard hidden, reload switches modes in both directions, and the old worker and icon are released. It also exercises navigation and the compact and wide layouts.

## Connection follow-up

The user subsequently confirmed that the activity card showed the expected information and that Discord displayed the updated PlayStation application icon. The dashboard uses the same polling and Discord publishing path as the tray monitor.

See [AUDIT.md](AUDIT.md) for the original findings and test coverage.
