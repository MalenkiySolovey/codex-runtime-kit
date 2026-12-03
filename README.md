# Codex Runtime Kit

`Codex.RuntimeKit` discovers local Codex installations, applies isolated configuration, manages owned processes and app-server connections, and renders usage in a verified Codex Desktop session.

- Target framework: `net10.0`
- Package ID: `Codex.RuntimeKit`
- Package version: `0.1.0-preview.23`
- Dependencies: Esprima 3.0.6 and Tomlyn 2.10.1

The library owns runtime discovery, the app-server transport, and Desktop app control. The host keeps account selection, credential storage, routing policy, application settings, UI, and application process registries.

The managed usage popover can show an API activity report supplied by the host. A verified chat is scoped to its bound API connection and a view without a chat is scoped to its selected default or draft. Official account UI remains native. The multiplexer also exposes `ApiTokenUsageObserved` for the host's opt-in collection. Each sample has an immutable execution scope and separately exposes the cumulative total and latest increment. These counts do not represent provider invoices.

## Codex Desktop discovery and compatibility

`CodexDesktopDiscovery` scans only explicitly configured MSIX package identities. It verifies the package name, publisher, application ID, manifest version, and that the executable resolves inside the package root. The default identity matches the official `OpenAI.Codex` MSIX package family. Discovery returns a short diagnostic code instead of exposing local paths in errors.

```csharp
using Codex.RuntimeKit.Desktop.Compatibility;
using Codex.RuntimeKit.Desktop.Discovery;

var discovered = new CodexDesktopDiscovery().Discover();
if (!discovered.IsAvailable)
{
    throw new InvalidOperationException(discovered.DiagnosticCode);
}

var compatibility = new CodexDesktopCompatibilityMatrix(verifiedBuildRules);
var support = compatibility.Evaluate(discovered.Installation!.Version);
```

Compatibility rules are explicit version ranges with a renderer-contract identifier. An unlisted build is `Unverified`; a rule with an unverified renderer contract is `Unsupported`. Nearby versions do not inherit support.

## Managed lifecycle and CDP

`CodexDesktopManagedLauncher` requires explicit consent, revalidates the MSIX identity, and checks for an existing official app process. An additional instance requires `AllowConcurrentIsolatedInstance`. Each launch uses a distinct renderer profile and `CODEX_HOME`, with CDP limited to an ephemeral loopback port. Set `ManagedProfileRoot` to choose where those two directories are created. The launcher strips inherited API credentials. Its Desktop session requests graceful window closure.

`CodexDesktopParentLifetime` clears inherited development lifetime settings from managed launch environments. On the verified Windows build `26.1117.4957.0`, a caller can explicitly bind a new launch to an owned supervisor process. The installed app uses its development parent-liveness option to request a normal Quit when that process exits. The caller owns the supervisor and must observe the actual Desktop process exit.

On Windows, discovery first reads the current user's MSIX package registration, then validates the package manifest identity, publisher, version, and executable path. It falls back to package-directory scanning when no current-user registration is available. If the MSIX entrypoint is a short-lived launcher, managed startup identifies the actual process from the loopback DevTools listener in that run's unique profile and verifies that process's executable image before returning a session.

`CodexDesktopDebugEndpoint.TryReadManagedProfile` accepts the browser endpoint only when the supplied profile matches the managed session and the loopback listener PID and executable match that session. `CodexDesktopDebugTransport` bounds target-list size and only attaches to a unique `app://-/index.html` page. Before exposing the session, it checks independent app-scheme, main-content, composer, and visible Codex-mode signals. Auxiliary pages and ambiguous targets are rejected.

```csharp
using Codex.RuntimeKit.Desktop.DebugTransport;

var ownerResolver = new WindowsCodexDesktopListenerOwnerResolver();
if (!CodexDesktopDebugEndpoint.TryReadManagedProfile(
        managedSession.ProfileDirectory,
        managedSession,
        ownerResolver,
        out var endpoint,
        out var diagnostic))
{
    throw new InvalidOperationException(diagnostic);
}

var transport = new CodexDesktopDebugTransport();
var targets = await transport.GetTargetsAsync(endpoint!);
var attached = await transport.AttachToMainRendererAsync(endpoint!, targets);
if (attached.Session is null)
{
    throw new InvalidOperationException(attached.DiagnosticCode);
}
```

The attached session intentionally has no public raw `Runtime.evaluate` or generic CDP command method.

## Bundled renderer extensions

`CodexDesktopExtensionHost` accepts only a caller-bundled package whose identifier and SHA-256 are present in the host's compiled allowlist. Scripts have a 64 KiB size cap, a tested desktop-version range, and must return a cleanup function. The host registers a removable new-document script, injects idempotently into the verified main renderer, and removes the old script on update or disable. The bootstrap rechecks the main app URL, content signals, and Codex mode before running after navigation. There is no provider-catalog script execution, remote source loading, marketplace, or file-path based loader.

Custom extensions supply their own anchors and clean up their roots, event handlers, and observers. The bundled usage extension detects the installed components in a Store-verified ASAR and selects its own anchors. Both scripts are embedded in the package and checked against reviewed SHA-256 hashes.

Set `CodexDesktopExtensionPackage.RestorePayloadOnReload` to false when the caller must revalidate a live binding before sending the next payload after a reload. Removal unregisters the reload script before cleaning the current document and can be retried on the same renderer channel when script removal fails.

For the bundled usage surface, construct `CodexDesktopNativeUsagePackage` with a platform adapter implementing `ICodexDesktopStorePackageVerifier`. After verifying the managed process and attaching with `CodexDesktopDebugTransport`, give the verified renderer to `CodexDesktopUsageAttachment`. The caller supplies display-only values through the requested native or fallback payload form. The attachment reports placement and compatibility states and removes its extension when disposed. The native recipe checks candidate asset integrity and falls back to the bundled toolbar indicator when it cannot identify the required components.

## Isolated configuration and process lifecycle

- `ConfigTomlStore` reads and changes the root credential-store setting. `CodexRoutingConfigStore` takes atomic file operations, state paths, and product-owned provider rules as inputs. It preserves unrelated TOML and the routing baseline during route changes.
- `CodexIsolatedConfig` renders a new profile's config. `CodexRuntimeAuthFile` accepts caller-supplied bytes for an isolated runtime home. The caller selects profiles, controls directory permissions, and owns credential persistence.
- `CodexProcessLauncher` validates profile arguments, sets child-only environment variables, and starts the selected CLI or Desktop executable. `CodexProcessLifecycle` checks persisted process identities and performs bounded stop. Desktop uses the verified exit supervisor on supported builds and a graceful window close otherwise.

### Managed connections and native workspace

`CodexProfileFiles` provisions an editable TOML under a stable connection ID. An API connection references its own published `models.json`. Official connections obtain their model view from native `model/list` under the bound authorization. `CodexModelCatalog` serializes external inventories using the selected native format and validates model, context and effort choices. The host supplies observed or user-configured capabilities. A profile's own settings compose over its host defaults, and the native runtime resolves trusted project and managed configuration layers. Explicit per-chat choices remain part of the native thread.

`CodexProfileRevisionStore` checks canonical source and catalog contents before publishing immutable snapshots. Every snapshot includes the profile, credential reference and revision, route and runtime fingerprints. Keep snapshots while a runtime or execution refers to them. `CodexProfileRevisionCoordinator` exposes the desired and verified applied revision and checks source data again at admission. The caller owns the native terminal signals and holds its execution lease through the turn, any queued work and approvals. The version-qualified native refresh path requires exclusive admission and a cold boundary. A loaded thread keeps its existing context until native unload and resume. Treat uncertain readback as unverified and withhold new admission until recovery.

Set `CodexIsolatedConfig.DesktopVersion` to the installed version when preparing a Desktop profile. On the verified build, an API profile gets picker defaults from the visible models in its exact validated catalog. Explicit picker options in the profile TOML take precedence. Ultra is enabled for compatible catalog entries and remains subject to native feature availability.

The managed adapter preserves Desktop's thread-level model and reasoning choices after checking the bound catalog. The workspace controls plugin and MCP settings. Desktop's tool configuration hints are discarded before the adapter forwards the thread request.

`CodexManagedWorkspace.PrepareWorker` prepares runtime options for a caller-owned worker. All workers under the same authorized workspace use its canonical `CODEX_HOME`, `sqlite_home`, rollouts and SQLite sidecars. Acquire the workspace startup lease through native initialization and use a compatible runtime. Use the private worker directory for logs and temporary data. Materialize API authorization through the injected revision-scoped credential command. Keep OAuth authorization in the bound process. Shared policy, project trust and resource installation remain native. Disable account-specific memories when using the common workspace.

`CodexThreadBindings` stores the thread owner, credential reference and revision, route revision, original profile revision ID, and optional native continuation lineage. Resolve the full binding before exposing a managed thread operation. Owner-only records support history coordination and require verified authorization for execution. The turn lease records the exact applied configuration and catalog for that execution. Use these leases together with Codex's writer locks and access conversation content through native APIs.

`CodexManagedDesktopBackend` supplies a single bound worker to a managed Desktop on the supported Windows Store build. Start it against an authorized `CodexManagedWorkspace`, provide it to `CodexProcessLaunchOptions.ManagedBackend`, and bind the owned Desktop process returned by the launch. The transport checks the Desktop process or its direct Electron child, and the native worker authenticates its own loopback socket. Connect the revision coordinator to `ApplyAsync` and use `NativeIdleBoundary` to request a fresh read after pending work settles.

The adapter holds admission while it checks native thread ownership, active turns, queues and pending responses. A compatible replacement opens the same workspace after the previous worker exits. The worker applies its immutable revision at startup and verifies the native configuration and model view. An API-backed Desktop reconnects to the replacement and receives its new model list before the revision becomes current. The host owns the Desktop window's lifecycle and disposes the backend when the session ends.

For official ChatGPT profiles, use `StartOfficialAsync` with a binding callback for the exact stored credential generation. `CodexNativeChatGptAccount.BindAsync` checks the effective native endpoints before sending credentials through the ephemeral account API and verifies the returned workspace identity. The official runtime obtains its catalogue from its authenticated native provider. A rejected credential closes admission to new execution and prompts the host to surface renewal for the bound account.

On the qualified Windows build, the adapter keeps the existing ChatGPT Desktop connection open while replacing the native worker. It waits for an idle boundary, verifies the loaded threads have canonical durable rollouts, and restores the native subscriptions before reopening admission. The replacement revalidates the same credential generation and uses the same thread IDs and workspace. The adapter carries forward accepted per-chat model and effort choices and uses the new profile defaults where the chat has no explicit selection. If it cannot establish verified native state, it withholds new execution.

Shared installed plugins, skills and rules use the native workspace. The supported native MCP OAuth store uses the Windows keyring or a file under `CODEX_HOME`. The managed adapter selects the workspace-local file mode to avoid reading the unmanaged keyring, requires the credential file to be absent, and rejects OAuth sign-in on that shared path. MCP OAuth requires a private credential scope.

`CodexDesktopProfileFolderAttachment` adds an action in the verified Codex header on Windows build `26.1120.6357.0`. The debug transport connects directly to the verified loopback listener. The host supplies the actual bound profile. The renderer signals the folder action, and the host validates and opens the canonical directory.

### Multiple connections in a managed Desktop

`CodexManagedDesktopBackend.StartMultiplexerAsync` hosts the same verified Desktop listener with a lazy pool of native workers for Windows Store `26.1120.6357.0` and CLI `0.171.0-alpha.13.2`. Supply a `CodexMultiplexerProfile` for each concrete saved account or API connection. Each supplies its canonical files, initial verified revision, revision callback, and native authorization callback for an official account. The same pool is available without a Desktop transport through `CodexAppServerMultiplexer`.

The pool holds one managed backend lease on the workspace. Native workers use the same `CODEX_HOME` and SQLite paths. Native Codex owns the history, archive, pagination, and native writer locks. An owned App Server runs with its immutable revision, private logs and temporary directory, and private authorization. An idle replacement revalidates the native profile and restores the verified subscriptions before admitting new execution. A disconnected worker keeps its writer leases while the outcome of an operation is unconfirmed.

| Consumer operation | RuntimeKit contract |
| --- | --- |
| Select the default for new chats | `ListProfiles`, `DefaultProfileId`, `SetDefaultProfile`. Allocation snapshots the selected connection and commits ownership before returning a native thread ID. |
| Open an existing chat | `FindThreadOwner`, `RequestAsync("thread/read", ...)`, `RequestAsync("thread/resume", ...)`. Unknown ownership allows a native history read. Execution requires the complete saved binding. |
| Select a composer view | Pass `contextThreadId` to an explicit profile read or call `SetDesktopThread` with the host's verified selection. Passing null restores the global view. The managed Desktop selector scopes requests to the active draft or owned chat. |
| Read profile data or prepare an explicit chat | Pass `profileId` to the classified `RequestAsync` calls. `GetProfileFiles` exposes the canonical files for that connection. Global writes are refused. |
| Send, steer, queue or stop | Call the classified native method with the thread ID and the installed protocol's turn ID where required. `GetExecution` reports the pinned profile revision, worker generation, native turn and managed execution ID. |
| Change the connection of an idle chat | After explicit user consent, `ReplaceIdleThreadConnectionAsync` verifies the admission revision, owner, native history, and stopped Goal. It prefers a verified native resume where possible. Otherwise it verifies a native continuation with `deferGoalContinuation`, archives the source, and durably publishes the successor under the same managed logical ID. The archived source remains available for recovery. |
| Propose and inspect a transfer | `ProposeMigrationAsync` verifies the idle boundary, model, and saved context. `MigrateIdleThreadAsync` requires consent for the exact proposal and repeats those checks. `ReadThreadMigrationHistory` reports the source and destination native IDs and recorded outcome. |
| Inspect or recover a worker | `GetRevision`, `GetWorkers`, `GetDesktopStatus`, `StopIdleProfileAsync` and `RecoverDisconnectedProfileAsync`. Recovery waits for owned process exit before new admission. Read native state before retrying an operation with an uncertain outcome. |

An unchanged transcript does not establish model-context compatibility. A saved encrypted item, unverified external context reference, unrecognized rollout, or separate stored resource link whose access cannot be verified blocks the transfer. Embedded media requires verified support from the selected target model. The managed client resolves prior IDs to the current logical chat; independent native clients can still see the archived source. Migration does not replay inference, repeat tools, or start a paused Goal.

After a same-thread replacement commits, the qualified Desktop connection receives the destination's confirmed model, effort and collaboration mode in its thread settings notification. Replies for an earlier owner generation cannot replace that view. The adapter does not replay a turn or replace a subsequent explicit composer selection.

The managed default sets the execution route for new chats. Scoped native account RPC does not switch the Desktop host's official sign-in, profile, or quota display. The version-qualified usage adapter applies only to third-party API profiles.

| Direction and methods | Scope and correlation |
| --- | --- |
| Frontend `initialize`, `initialized` | One Desktop handshake and independent verified native handshakes. The client can suppress stream notifications, while the pool still receives terminal lifecycle events. |
| `thread/list`, project and shared-resource reads | One native history query in the common workspace. Native cursors and ordering are preserved. Live status is overlaid only from the verified owner. |
| `thread/start`; thread lifecycle, history and archive | New allocation uses the default or explicit profile at ingress. Continuing and mutating calls resolve the saved owner, credential generation and route. |
| `turn/start`, `turn/steer`, `turn/interrupt`, queue, goal and inline review | A writer lease pins the worker generation and revision. Steering and interrupts must name the active native turn. Queue and goal work holds the lease through native reconciliation. |
| `model/list`, account, limits and config reads | Owner context or global default. Model cursors belong to the originating worker and generation. Credential fields are excluded from the renderer's config view. |
| `account/gatewayOAuth/read` | Desktop startup reads the selected worker's native gateway policy and readiness. Any explicit provider must match that worker's effective provider. Gateway login and cancellation remain outside this transport. |
| Thread, turn, item and usage notifications | Ordered on the owning worker's link and forwarded only with a verified thread binding and matching lifecycle. |
| Native approvals, user input, MCP elicitation and dynamic tool calls | Frontend IDs are unique to the connection. Native IDs and the originating worker are preserved for replies and resolved events. Authorization refresh and unsupported attestation fail closed. |
| Config writes, auth changes, remote control, unknown methods and unbound mutations | Refused by the versioned allowlist. Scoped canonical profile edits use the revision watcher; Desktop's global defaults write is outside this contract. |

## Runtime discovery

```csharp
using Codex.RuntimeKit.Discovery;

var resolver = new CodexRuntimeResolver();
var runtime = resolver.ResolveCurrentRuntime(overridePath: null);

if (!runtime.IsAvailable)
{
    throw new InvalidOperationException("No Codex executable was found.");
}

Console.WriteLine($"{runtime.ExecutablePath} ({runtime.Version})");
```

Discovery checks an existing explicit override first, then versioned installer directories, the well-known installer path, and PATH. Capability results are cached by executable file identity. `RuntimeDiscoveryOptions` can override paths, executable names, probe timeouts, and executable argument prefixes for wrappers and synthetic tests.

## App-server transport

```csharp
using Codex.RuntimeKit.AppServer;

await using var client = new CodexAppServerClient(new AppServerClientOptions
{
    ExecutablePath = runtime.ExecutablePath,
    CodexHome = isolatedCodexHome,
    ClientInfo = new AppServerClientInfo("ExampleHost", "Example Host", "1.0.0"),
});

client.EventReceived += (_, eventArgs) =>
    Console.WriteLine($"Received app-server event: {eventArgs.Method}");

await client.StartAsync();
var account = await client.RequestAsync("account/read", new { refreshToken = false });
await client.StopAsync();
```

The transport starts only the executable supplied by the caller, performs the `initialize` → `initialized` handshake, and reads newline-delimited JSON messages. It does not add a `jsonrpc` envelope. Requests are correlated by ID; notifications and server-initiated messages are exposed through `EventReceived`. Callers can provide an `IAppServerProcessLifecycleObserver` to connect process start and exit to host-owned lifecycle tracking.

The client sets the child process `CODEX_HOME` to the supplied directory and removes inherited `OPENAI_API_KEY` and `CODEX_API_KEY` variables. It does not read, create, or select user accounts. Probe processes use a temporary `CODEX_HOME`, remove inherited credential variables, and use bounded timeouts and output capture.

`CodexAppServerLoginSession` uses the same transport for browser login and reports the authorization URL and completion to the host. `CodexUsageResponseParser` exposes account, rate-limit, and activity observations. Identity interpretation, billing, and text for users belong to the consumer.

See the [Codex app-server protocol documentation](https://developers.openai.com/codex/app-server/) for the current wire protocol.

## Building and testing

The repository pins .NET SDK `10.0.404` in `global.json`.

```powershell
dotnet restore Codex.RuntimeKit.slnx
dotnet test Codex.RuntimeKit.slnx --configuration Release
pwsh -NoProfile -File eng/quality/verify.ps1
node --test tests/renderer/managed-profile-selector.test.cjs tests/renderer/managed-api-usage.test.cjs
```

The test server and the selector's DOM fixture are synthetic. Tests do not require a signed-in Codex session or an installed user runtime.
