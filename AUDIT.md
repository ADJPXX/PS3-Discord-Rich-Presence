# Concurrency and Reliability Audit

## PS3 Discord Rich Presence · November 18, 2026

This audit covers the original implementation at commit `cf07c7049e192e43fa24ea24cffafde99e70766b`. The findings below describe that baseline. The fixes are in the current source tree. The audit, change report, and test suite are maintained in English.

## Phase 1 · Architecture and state

### Inputs, outputs, and process boundaries

| Boundary | Entry point | Data flow |
| --- | --- | --- |
| Windows and WPF | `App.xaml` and `App.OnStartup` in `App.xaml.cs` | WPF starts the application and its dispatcher. The application reads `PS3config.json` beside the executable, starts the background monitor, and presents a notification area icon or status window. |
| Configuration editor or another process | `ConfigService.ReadJsonAsync` | The local JSON file can be created or edited by the user or another application while the monitor is running. |
| Windows Registry | `StartupService.ApplyStartupSetting` | The current user's Run key stores or removes the preference to start the application at sign-in. |
| PlayStation 3 and webMAN | `WebManService.ReadStatusAsync` | HTTP requests read the webMAN status page, game title, XMB or multiMAN state, and temperature values. |
| Status page parser | `HtmlParserService.Parse` | HTML is converted to a `GameInfo` record. |
| GameTDB | `GameImageService.GetImageAsync` | HTTPS requests look up regional game cover art from a title ID. |
| Discord Desktop | `DiscordService.ConnectAsync` and `DiscordService.UpdateAsync` | The app discovers a local Discord named pipe, completes the RPC handshake, and sends Rich Presence commands. |
| Windows Explorer | `IconHelper.GetTrayIcon` and `App.OnExit` | The tray icon is loaded from the app resources, shown by the notification area and released during shutdown. |
| Build and release | `PS3DiscordRichPresence.sln` and `.github/workflows/release.yml` | GitHub Actions restores dependencies, runs the regression suite, and publishes a self-contained, single-file x64 executable. |

### Shared state and lifetimes

| State | Writers and readers | Concurrency concern |
| --- | --- | --- |
| Configuration JSON | The application reads while an editor or another process may write. | A read can capture a partial or changing document. Initial file creation can race between two app instances. |
| Discord connection, pipe, and protocol state | The monitor sends commands while a separate session reader receives events and acknowledgements. | A connected pipe does not mean the handshake or a presence update was accepted. Shutdown must stop and drain the reader. |
| Latest monitor view | The background worker publishes an immutable snapshot. The WPF dispatcher reads it. | Only the dispatcher owns controls, timers, menus, and tray resources. A worker callback must not touch controls after shutdown. |
| HTTP clients and responses | The monitor owns webMAN and image services. A single worker awaits their operations. | Every response and service must be disposed. Cancellation and time limits must cover body reads as well as headers. |
| Startup preference | One app instance reads and may update the current user's Run key. | A preference write should not prevent the core monitor from starting. |
| Game session and confirmation | The sequential monitor worker owns the title key, start time, temperatures, and last acknowledged Discord activity. | A reconnect invalidates prior delivery confirmation. A different title ID must start a new activity timer. |
| OS icon handle | The WPF application owns the loaded icon and the notification-area wrapper. | Both are resources and have separate disposal paths. |

### Critical dependency graph

```text
WPF startup
  → read and validate configuration
  → attempt optional Windows startup preference
  → read the PS3 status page
  → parse a recognized webMAN response
  → look up optional game cover art
  → connect or reconnect to Discord RPC
  → send SET_ACTIVITY and match the acknowledgement nonce
  → publish one immutable status snapshot to the dispatcher
  → poll again or drain the worker during shutdown
```

Configuration, HTTP, cover lookup, Discord RPC, and shutdown are sequential dependencies. A failure in one stage must become visible and recover on a later poll. The dispatcher remains the only owner of WPF controls.

## Phase 2 · Findings and regressions

Severity reflects user impact in the baseline. High findings can stop monitoring, corrupt configuration, or leave work and resources alive. Medium findings produce recoverable outages, wasted work, or incorrect status. Low findings affect presentation, efficiency, or packaging.

### Application lifecycle and monitoring

#### APP-01 · [HIGH] A disconnect between two status requests stops presence updates

- **Origin:** `App.xaml.cs` — `App.MainAsync`; `Services/DiscordService.cs` — `Update`.
- **Trigger:** 1. A probe to the PS3 root succeeds. 2. The separate status request disconnects or returns no body. 3. The caller gets `null`, dereferences the missing game, and the worker never reaches another poll.
- **Cause and fix:** The first successful probe did not guarantee that the second request contained a valid status. The monitor now uses one bounded status read per poll and skips activity publication when that read fails.
- **Regression coverage:** `MissingStatusDoesNotPublishNullOrEndMonitoring`; `BrokenReadsAndNonSuccessResponsesRecoverOnNextPoll`.

#### APP-02 · [HIGH] Shutdown races pending operations and leaks resources

- **Origin:** `App.xaml.cs` — `App.OnStartup`, `App.MainAsync`, `App.UpdateTrayTooltip`, `App.OnExit`; `Helpers/IconHelper.cs` — `GetTrayIcon`.
- **Trigger:** 1. A worker or tray operation begins an HTTP or pipe request. 2. The user exits. 3. Shutdown cancels a token and disposes the tray immediately, while I/O or a dispatcher callback is still pending.
- **Cause and fix:** The baseline discarded task references and did not await cancellation or observe all exceptions. `MonitorSession` now retains and drains the worker. The dispatcher stops its timer, awaits cleanup, then disposes the tray wrapper and icon handle.
- **Regression coverage:** `ConcurrentStopsWaitForWorkerCleanupAndReturnTheSameCompletion`; `FatalWorkerErrorPreservesVisibilityAndWaitsForCleanup`; `DashboardIsVisibleOnlyInWindowModeAndReloadWaitsForCleanup`; `AbruptCancellationOfStatusReadSkipsAllOutputs`.

#### APP-03 · [MEDIUM] The tray combines readings from different polling cycles

- **Origin:** `App.xaml.cs` — `App.MainAsync` and `App.UpdateTrayTooltip`.
- **Trigger:** 1. The monitor stores readings for game A. 2. A separate tray probe begins. 3. The monitor replaces the game state with game B or `null` before the tooltip is assembled.
- **Cause and fix:** Independent probes and repeated reads of mutable state can mix different snapshots or throw on a null game. One poll now creates an immutable view shared with the dispatcher.
- **Regression coverage:** `TooltipAndPresenceUseOneSampleAndDoNotDuplicateUnits`; `Ps3StatusRemainsAvailableWhenDiscordIsOffline`.

#### APP-04 · [LOW] Temperature labels and separators are duplicated or empty

- **Origin:** `App.xaml.cs` — `App.UpdateTrayTooltip`; `Services/HtmlParserService.cs` — temperature parsing.
- **Trigger:** 1. Temperature display is enabled. 2. The parser formats CPU and RSX readings. 3. The tray adds labels and units again, or sends a separator when both sensors are missing.
- **Cause and fix:** Parsing and presentation both formatted the same values. The poll now joins only present readings once and shares that text with the tray and Discord.
- **Regression coverage:** `TooltipAndPresenceUseOneSampleAndDoNotDuplicateUnits`.

#### APP-05 · [MEDIUM] Disabling the tray leaves no visible app controls

- **Origin:** `App.xaml.cs` — `App.OnStartup`; `App.xaml`; `MainWindow.xaml.cs`.
- **Trigger:** 1. Set `MinimizeToTray` to false. 2. Start the application. 3. The code skips tray creation and shows no window or exit command.
- **Cause and fix:** The baseline constructed its only controls in the tray branch. A status window now supports configuration waits, non-tray mode, fatal errors, and the same orderly exit flow.
- **Regression coverage:** `DashboardIsVisibleOnlyInWindowModeAndReloadWaitsForCleanup`; `FatalWorkerErrorPreservesVisibilityAndWaitsForCleanup`.

#### APP-06 · [LOW] Games with identical names inherit the previous timer

- **Origin:** `Services/DiscordService.cs` — `GetCurrentTime`; `App.xaml.cs` — `App.MainAsync`.
- **Trigger:** 1. Start a game. 2. Switch to a different title ID with the same displayed name. 3. The baseline compares names and keeps the old start time.
- **Cause and fix:** The session key ignored the game identifier. `PresenceMonitor` uses the title ID when available.
- **Regression coverage:** `TwoTitleIdsWithSameNameStartDistinctSessions`.

#### APP-07 · [LOW] Identical activities are sent repeatedly at a fixed outage cadence

- **Origin:** `App.xaml.cs` — `App.MainAsync`.
- **Trigger:** 1. Keep the same game and temperatures. 2. Each cycle repeats the same RPC update. 3. A long outage continues at the normal fixed interval.
- **Cause and fix:** The loop did not remember confirmed content or distinguish a sustained outage. The monitor skips an already acknowledged activity, retries unacknowledged updates, and backs off after repeated failures.
- **Regression coverage:** `IdenticalActivityIsRetriedUntilAcknowledgedAndRepublishedOnReconnect`; `SustainedOutageBacksOffAndRecoveryRestoresConfiguredCadence`.

### Configuration and Windows startup

#### CFG-01 · [HIGH] First run blocks the UI and hides configuration errors

- **Origin:** `Services/ConfigService.cs` — baseline `ReadJson` and `WaitIpChange`; `App.xaml.cs` — `App.OnStartup`.
- **Trigger:** 1. Start with the placeholder IP, partially edited JSON, or a locked file. 2. A synchronous loop retries and calls `Thread.Sleep` on the dispatcher. 3. The user sees neither an app window nor a useful reason.
- **Cause and fix:** Configuration waiting ran synchronously before the UI and could not be canceled. The current reader waits asynchronously, reports the file and error, and accepts a repaired configuration.
- **Regression coverage:** `MissingFileWaitsForUserAndCancelsPromptly`; `InvalidSnapshotIsReportedAndRepaired`; `LockedFileCanBeReadAsSoonAsEditorReleasesIt`; `PermanentReadFailureIsReportedToCaller`; `InvalidEncodingCanBeReplacedByExistingUtf16Config`.

#### CFG-02 · [HIGH] Concurrent first launches overwrite a user edit

- **Origin:** `Services/ConfigService.cs` — baseline `ReadJson`.
- **Trigger:** 1. Two instances see no JSON file. 2. One publishes a template, then the user saves the real IP. 3. The other performs an overwrite and truncates the user's file.
- **Cause and fix:** Existence check and overwrite were separate operations. Each instance now writes a unique completed staging file and publishes it with a non-overwriting move.
- **Regression coverage:** `ConcurrentFirstRunPublishesACompleteTemplateOnceAndPreservesEdits`.

#### CFG-03 · [HIGH] The consumed configuration differs from the validated snapshot

- **Origin:** `Services/ConfigService.cs` — baseline `WaitIpChange` and `ReadJson`.
- **Trigger:** 1. The first read validates an IP. 2. An editor starts another write. 3. A second read parses a different, partial or invalid document.
- **Cause and fix:** Validation discarded the first deserialized object. Each attempt now reads, deserializes, validates, and returns one consistent snapshot.
- **Regression coverage:** `ValidatedSnapshotIsReturnedWithoutASecondRead`.

#### CFG-04 · [HIGH] A minimal documented JSON loses default settings

- **Origin:** `Services/ConfigService.cs` and `Models/Config.cs`.
- **Trigger:** 1. Create a JSON file with only `Ip`. 2. Deserialization initializes missing values to zero and false. 3. The app receives an invalid client ID and loses its tray default.
- **Cause and fix:** Defaults existed only in the template writer. Defaults now live on the model, including the built-in client ID and tray preference.
- **Regression coverage:** `MinimalReadmeConfigKeepsClientAndTrayDefaults`; `InvalidSnapshotIsReportedAndRepaired`.

#### CFG-05 · [MEDIUM] Excessively large intervals make `Task.Delay` fail

- **Origin:** `Services/ConfigService.cs` and baseline `App.MainAsync`.
- **Trigger:** 1. Set an interval to `int.MaxValue` seconds. 2. The baseline clamps only to a minimum. 3. `Task.Delay` rejects the value and the worker ends.
- **Cause and fix:** An integer can exceed the maximum finite timer duration. The reader now clamps to valid timer bounds.
- **Regression coverage:** `AllIntervalsAreValidForTaskDelay`.

#### CFG-06 · [MEDIUM] An oversized configuration is fully allocated before validation

- **Origin:** `Services/ConfigService.cs` — baseline `WaitIpChange` and `ReadJson`.
- **Trigger:** 1. Save an unrelated large document as `PS3config.json`. 2. The app materializes it as a string. 3. A repeated parse failure allocates it again.
- **Cause and fix:** Local file reads had no size limit. The reader caps the file at 64 KiB, prevents an in-place writer from changing the snapshot, and verifies the complete read.
- **Regression coverage:** `OversizedConfigCanBeRepairedWithoutDeserializingIt`.

#### REG-01 · [HIGH] An optional Registry error prevents monitoring

- **Origin:** `Services/StartupService.cs` — `ApplyStartupSetting`; `Services/MonitorSession.cs` — `RunPollingAsync`.
- **Trigger:** 1. The current user may read but not write the Run key. 2. The requested startup setting already matches. 3. An unnecessary write fails before the first PS3 poll.
- **Cause and fix:** Optional startup preferences were coupled to the core monitor. The service now reads first and writes only when the value must change. A warning remains visible while PS3 polling proceeds.
- **Regression coverage:** `MatchingSettingNeedsNoWriteAccess`; `FailedRegistryWriteRemainsObservable`; `RegistryDeniedStillPollsAndShowsActionableWarning`.

#### REG-02 · [MEDIUM] Sign-in registration starts only the dotnet host

- **Origin:** `Services/StartupService.cs` — `ApplyStartupSetting`.
- **Trigger:** 1. Run the application DLL through `dotnet.exe`. 2. Enable startup. 3. The Run entry launches the host without the application path.
- **Cause and fix:** The host executable and managed entry assembly have different paths. The registered command now includes the quoted absolute assembly path.
- **Regression coverage:** `DotnetHostRegistersTheEntryAssemblyAndCanBeRemoved`; `MissingExecutableOrManagedEntryCannotOverwriteSetting`.

### Discord IPC

#### IPC-01 · [HIGH] A pipe connection is treated as a completed Discord handshake

- **Origin:** `Services/DiscordService.cs` — baseline `IsPipeConnected`, `ConnectPipe`, and `Receive`.
- **Trigger:** 1. Windows opens a Discord pipe. 2. The handshake response is an error or unrelated event. 3. The app reports connected without seeing `READY`.
- **Cause and fix:** Physical pipe state was exposed before protocol readiness, and the client ID was not sent in its expected form. The current session is private until a valid `DISPATCH/READY` arrives and the ID is sent as a decimal string.
- **Regression coverage:** `OnlyReadyPublishesConnectionAndHandshakeUsesStringId`; `UnrecognizedHandshakeIsClosedAndNextPipeTried`.

#### IPC-02 · [HIGH] A silent pipe blocks polling or shutdown

- **Origin:** `Services/DiscordService.cs` — baseline `ConnectPipe`, `Send`, and `Receive`.
- **Trigger:** 1. A pipe opens quickly. 2. The other endpoint stops reading or returns only part of a frame. 3. Synchronous I/O blocks without the caller's cancellation token.
- **Cause and fix:** The original timeout covered connection only. The current transport uses asynchronous I/O and deadlines for handshake, reads, writes, and commands. Session shutdown cancels and awaits its reader.
- **Regression coverage:** `SilentHandshakeTimesOutAndDisposesTransport`; `CancellationDuringPartialHandshakePropagates`; `BlockedAsyncWriteCanBeCanceled`; `WindowsPipeReadIsCanceledDuringAnIncompleteHandshake`; `CancelingQueuedCommandPreservesOwnersConnection`.

#### IPC-03 · [HIGH] Sending, rejection, and acknowledgement are treated as the same result

- **Origin:** `Services/DiscordService.cs` — baseline `Send`, `Update`, `ClearActivity`; `Services/PresenceMonitor.cs`.
- **Trigger:** 1. The app sends an activity or removal. 2. The pipe write fails or Discord rejects it. 3. The app marks the action complete without reading a matching response.
- **Cause and fix:** Baseline sends swallowed errors and returned no result. A session reader now handles PINGs and correlates each command with its nonce. The monitor retries unconfirmed commands.
- **Regression coverage:** `RejectedClearReturnsFalseAndDisconnects`; `MissingAcknowledgementExpiresAndReleasesSession`; `BrokenWriteIsNotReportedAsDeliveredAndCanReconnect`; `IdleReaderAnswersPingBeforeNextCommand`; `FifthConsecutiveFailureClearsOnceAfterConfirmationAndRetriesFailure`; `ConcurrentCallersCompleteWithUniqueAcknowledgedCommands`.

#### IPC-04 · [HIGH] An untrusted frame length controls memory allocation

- **Origin:** `Services/DiscordService.cs` — baseline `Receive`.
- **Trigger:** 1. A peer sends an invalid or incomplete header. 2. The client trusts its length. 3. An allocation becomes too large, fails, or waits indefinitely for missing bytes.
- **Cause and fix:** The baseline did not validate length or opcode before allocating. The reader now caps frames at 64 KiB and rejects malformed JSON.
- **Regression coverage:** `InvalidOrIncompleteFrameReleasesCandidate`; `UnrecognizedHandshakeIsClosedAndNextPipeTried`.

#### IPC-05 · [MEDIUM] Activity timestamps use an inconsistent unit

- **Origin:** `Services/DiscordService.cs` — baseline `Update`.
- **Trigger:** 1. Provide a known UTC start time. 2. The app serializes milliseconds where the RPC timestamp expects seconds. 3. The displayed timestamp is off by a factor of 1,000.
- **Cause and fix:** The timestamp conversion used the wrong Unix unit. The current serializer sends seconds.
- **Regression coverage:** `UpdateWaitsForMatchingAcknowledgementAndSerializesTimestampInSeconds`.

#### IPC-06 · [LOW] Long Unicode titles exceed the text budget

- **Origin:** `Services/DiscordService.cs` — baseline `Update`.
- **Trigger:** 1. webMAN returns a long or multibyte title. 2. The app copies the title into activity and image text. 3. RPC rejects a payload beyond its text budget.
- **Cause and fix:** The baseline did not limit text by UTF-8 bytes. The current code truncates at a code-point boundary.
- **Regression coverage:** `LongUnicodeTitleFitsTheActivityTextWithoutSplittingAnEmoji`.

### Network and parsing

#### NET-01 · [MEDIUM] HTTP responses and clients outlive their operations

- **Origin:** `Services/WebManService.cs` — baseline `IsPS3OnlineAsync` and `GetHtmlAsync`; `Services/GameImageService.cs` — `GetImageAsync`.
- **Trigger:** 1. A response completes without explicit disposal. 2. Another operation starts as the app exits. 3. The request is not connected to a cancellation or service shutdown path.
- **Cause and fix:** The original services did not implement a coordinated lifetime or receive a caller token. The monitor now owns disposable services, passes cancellation through requests and disposes every response.
- **Regression coverage:** `PollsStatusDirectlySupportsIPv6AndDisposesEveryResponse`; `WebManCancellationDoesNotBecomeOffline`; `CallerCancellationWinsAgainstConcurrentTransportFailure`; `CoverCancellationPropagatesAndDoesNotCacheFailure`.

#### NET-02 · [MEDIUM] Valid IPv6 input produces an invalid URL

- **Origin:** `Services/ConfigService.cs` — baseline `WaitIpChange`; `Services/WebManService.cs` — baseline HTTP URL construction.
- **Trigger:** 1. Configure a valid IPv6 literal. 2. Validation accepts it. 3. String concatenation builds a URI without IPv6 brackets and the app reports the console offline.
- **Cause and fix:** Address validation and URI construction used different syntax rules. The service now uses `IPAddress` and `UriBuilder`.
- **Regression coverage:** `PollsStatusDirectlySupportsIPv6AndDisposesEveryResponse`.

#### NET-03 · [MEDIUM] Status content can exhaust memory or decode incorrectly

- **Origin:** `Services/WebManService.cs` — baseline `GetHtmlAsync` and `GetGameInfoAsync`; `Services/HtmlParserService.cs` — `Parse`.
- **Trigger:** 1. The status endpoint returns a very large page or bytes that do not match its charset. 2. The app materializes and parses the whole body. 3. Memory grows or replacement characters corrupt the title.
- **Cause and fix:** The original HTTP boundary had no response-size bound or strict decoding. The current reader caps the page, respects its charset and BOM, and limits parser depth.
- **Regression coverage:** `InvalidEncodingAndOverBudgetDocumentsAreUnavailable`; `DeclaredLegacyEncodingAndUnicodeBomPreserveTheTitle`; `BrokenReadsAndNonSuccessResponsesRecoverOnNextPoll`.

#### HTML-01 · [MEDIUM] Unrelated pages and controls are mistaken for games or XMB

- **Origin:** `Services/HtmlParserService.cs` — baseline `Parse`, `ParseGame`, and `ParseGameType`.
- **Trigger:** 1. webMAN returns a maintenance page or an unrelated link. 2. The first generic target link decides game or XMB, and its next text node becomes the title. 3. A page control or separator is published as a game.
- **Cause and fix:** Generic HTML structure was mistaken for webMAN markers and entities were not decoded. The parser now checks recognized status markers and title-link structure.
- **Regression coverage:** `UnrecognizedPagesAreUnavailable`; `ParserDistinguishesTitleXmbAndManagerAndDecodesText`; `OlderTitleLinksNeedAWebManMarkerAndExplicitXmbWins`; `MissingGameNameDoesNotConsumeAStatusControl`.

#### HTML-02 · [MEDIUM] Temperature readings lose line breaks or units

- **Origin:** `Services/HtmlParserService.cs` — baseline temperature parsing.
- **Trigger:** 1. The console reports CPU and RSX on separate lines or uses Fahrenheit. 2. The baseline regular expression does not cross lines and assumes Celsius. 3. A reading is missing or is labeled with the wrong unit.
- **Cause and fix:** Parsing depended on a specific page layout and fixed units. The current parser handles multiline content and preserves reported units.
- **Regression coverage:** `TemperatureKeepsTheReportedUnits`; `ParserDistinguishesTitleXmbAndManagerAndDecodesText`.

### Cover lookup and packaging

#### ART-01 · [HIGH] Slow cover lookup blocks game updates and shutdown

- **Origin:** `Services/GameImageService.cs` — `GetImageAsync`; baseline `App.MainAsync`.
- **Trigger:** 1. Enter a game while GameTDB is slow. 2. Regional requests run sequentially without one total deadline. 3. A game change or exit cannot cancel the pending lookup.
- **Cause and fix:** The baseline relied on per-request timeouts and did not share cancellation or cache the last title result. The current lookup has a shared deadline, caller cancellation, and expiring fallback and cover cache entries.
- **Regression coverage:** `CoverSearchDeadlineAndTemporaryFailureCacheBoundWorkAndAllowRecovery`; `CoverCancellationPropagatesAndDoesNotCacheFailure`; `ConcurrentCoverLookupsKeepEachResultPairedWithItsOwnTitle`.

#### ART-02 · [MEDIUM] Any successful HTTP response is accepted as a cover

- **Origin:** `Services/GameImageService.cs` — `GetImageAsync`.
- **Trigger:** 1. A regional cover endpoint returns maintenance HTML or HTTP 204. 2. HTTP success is treated as an image. 3. The app publishes a URL with no usable artwork.
- **Cause and fix:** The baseline checked only the status code and accepted unvalidated title IDs. The client now validates IDs and skips declared empty or incompatible responses.
- **Regression coverage:** `MissingOrInvalidTitleMakesNoCoverRequest`; `CoverSkipsMissingOrHtmlResponsesCachesSuccessAndDisposesResources`; `CoverSkipsEmptySuccessAndRecoversFromBrokenTransport`.

#### PKG-01 · [LOW] An unused SQLite dependency is shipped

- **Origin:** `PS3DiscordRichPresence.csproj` — package references and build restore.
- **Trigger:** 1. Restore the baseline solution with NuGet auditing enabled. 2. SQLite brings a native dependency with advisory NU1903. 3. No application code uses the database package.
- **Cause and fix:** An obsolete package reference remained in the project. It was removed, and the dependency manifest is covered by a regression test.
- **Regression coverage:** `ApplicationManifestDoesNotShipUnusedSqliteLibraries`.

## Phase 3 · Fix map

| Finding groups | Main implementation |
| --- | --- |
| APP-01 to APP-07 | [App.xaml.cs](App.xaml.cs), [MainWindow.xaml](MainWindow.xaml), [MainWindow.xaml.cs](MainWindow.xaml.cs), [Services/MonitorSession.cs](Services/MonitorSession.cs), [Services/PresenceMonitor.cs](Services/PresenceMonitor.cs) |
| CFG-01 to CFG-06 | [Services/ConfigService.cs](Services/ConfigService.cs), [Models/Config.cs](Models/Config.cs) |
| REG-01 and REG-02 | [Services/StartupService.cs](Services/StartupService.cs), [Services/MonitorSession.cs](Services/MonitorSession.cs) |
| IPC-01 to IPC-06 | [Services/DiscordService.cs](Services/DiscordService.cs), [Services/PresenceMonitor.cs](Services/PresenceMonitor.cs) |
| NET-01 to NET-03 and HTML-01 to HTML-02 | [Services/WebManService.cs](Services/WebManService.cs), [Services/HtmlParserService.cs](Services/HtmlParserService.cs) |
| ART-01 and ART-02 | [Services/GameImageService.cs](Services/GameImageService.cs) |
| PKG-01 and release checks | [PS3DiscordRichPresence.csproj](PS3DiscordRichPresence.csproj), [PS3DiscordRichPresence.sln](PS3DiscordRichPresence.sln), [.github/workflows/release.yml](.github/workflows/release.yml) |

The monitoring path now confirms each stage independently: a valid webMAN sample, an RPC response matching the command nonce, and a published status snapshot. Missing PS3 data skips activity updates. An unconfirmed removal is retried. Cover lookup failure does not block the next status cycle.

## Phase 4 · Test coverage and environment checks

The suite uses xUnit, NSubstitute and local doubles for HTTP, configuration files, the Windows Registry, Discord IPC, clocks, and dispatcher lifetime. Its cases cover invalid and locked JSON, concurrent file creation, response disposal, IPv6, parser boundaries, cancellation, RPC handshakes, malformed frames, rejected acknowledgements, concurrent commands, reconnects and shutdown.

The saved Release result from before the English-language edits records 104 passing test cases. Tests were not run during the language migration. Run the commands in the README to validate the current source.

The console check confirmed that webMAN could return the XMB status and temperature data. The actual tray executable still timed out on the local PS3 request while the separate Discord client probe confirmed its own XMB update. The current diagnosis is per-application WireSock routing; the console's single-IP tunnel exclusion remains pending. Game-in-progress behaviour was not verified on the physical console.

For the external protocol and component references, see [WPF threading](https://learn.microsoft.com/en-us/dotnet/desktop/wpf/advanced/threading-model), [Discord RPC](https://docs.discord.com/developers/topics/rpc), [webMAN status generation](https://github.com/aldostools/webMAN-MOD/blob/master/include/cpursx.h), and [Hardcodet TaskbarIcon disposal](https://github.com/hardcodet/wpf-notifyicon/blob/0a9d1a92914db8fb6b1cca1f073469644cd9bf3b/src/NotifyIconWpf/TaskbarIcon.cs).
