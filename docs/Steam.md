# Optional Steam presence

**Account risk.** This uses unofficial Steam client automation through [SteamKit2](https://github.com/SteamRE/SteamKit). Section 4 of the [Steam Subscriber Agreement](https://store.steampowered.com/subscriber_agreement/#4) prohibits automation and allows Valve to restrict or terminate accounts. Leave it disabled if unsure. Only use your own account. Publishing sets this session **Online**, which can affect visibility even if your desktop client is invisible.

1. Set `Steam.Enabled` to `true` in the Steam section of the configuration, save `PS3config.json` and **Exit** the monitor, including any tray instance.
2. In PowerShell, from the executable's folder, run `.\PS3DiscordRichPresence.exe --steam-login`. Scan the private QR code with Steam Guard in the Steam mobile app and approve the sign-in on this PC. Close the dialog and start the app normally.
3. Check **Diagnostics** or **Copy diagnostics**. The app reports title changes and clears its game on the first XMB, multiMAN, unknown title, timeout or missing reading. It logs off when idle. Discord keeps its own five-failure threshold.

The account name and refresh token are encrypted with Windows DPAPI for the current user in `%LOCALAPPDATA%\PS3DiscordRichPresence\steam-session.dat`. Keep credentials out of JSON. To sign out or change accounts, **Exit**, then run `.\PS3DiscordRichPresence.exe --steam-logout`. This requests revocation and deletes the local session even when offline. If Steam does not confirm, remove the session in Steam Guard's **Authorized Devices**. Setting `Steam.Enabled` to `false` and reloading stops the integration but keeps the saved sign-in.

**Concurrent play.** The app pauses when Steam reports another playing session and resumes with the latest title when released. If Steam replaces the login, reload configuration after the other session ends. Session notifications can arrive late. Avoid simultaneous play. A sent update does not guarantee visibility to friends.

**Safe test.** Run `dotnet test .\PS3DiscordRichPresence.sln -c Release --filter FullyQualifiedName~Steam` with the .NET 10 SDK to simulate start, switch, close, loss of contact, reconnect and session conflicts without a Steam account. For a live check on your own account, close other games first, start a PS3 game, switch titles, then return to XMB. Confirm each change in Steam and check that Discord still works after disabling Steam and reloading.
