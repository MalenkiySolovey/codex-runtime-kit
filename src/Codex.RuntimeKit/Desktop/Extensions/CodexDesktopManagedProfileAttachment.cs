using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Codex.RuntimeKit.AppServer;
using Codex.RuntimeKit.Configuration;
using Codex.RuntimeKit.Desktop.DebugTransport;
using Codex.RuntimeKit.Desktop.Discovery;
using static Codex.RuntimeKit.AppServer.CodexMultiplexerProtocol;

namespace Codex.RuntimeKit.Desktop.Extensions;

/// <summary>Secret-free product metadata for one connection in a managed Codex window.</summary>
public sealed record CodexManagedConnectionLabel(Guid ProfileId, string Label, bool Api, bool Available);

/// <summary>Binds a profile selector to one qualified renderer and its already authenticated App Server.</summary>
public sealed class CodexDesktopManagedProfileAttachment
{
    private const string ExtensionId = "ccc.managed-profiles";
    private const string ArchiveHash = "C524092E7DF40F372081771FE2AFE1B2FDF4920C6DF014C5432B4517A5330BA0";
    private const string ScriptHash = "91B12096FA64820E674491F2453108DEA62C9A4EF85C58D7CE041562270DD02D";
    private const string ResourceName = "Codex.RuntimeKit.Desktop.Extensions.CodexDesktopManagedProfiles.js";
    private const int PageSize = 32;
    private static readonly Version VerifiedVersion = new(26, 1120, 6357, 0);
    private const string ReadInteraction = """
        (() => location.href === 'app://-/index.html' ?
            window.__CODEX_RUNTIME_KIT_EXTENSIONS__?.['ccc.managed-profiles']?.consume?.() ?? null : null)()
        """;

    public async Task<CodexDesktopExtensionResult> RunAsync(CodexDesktopInstallation installation,
        string userDataDirectory, int processId, DateTimeOffset startedAt, CodexAppServerMultiplexer multiplexer,
        Func<IReadOnlyList<CodexManagedConnectionLabel>> readLabels,
        Action<Guid, long> selectDefault, Action<string>? openFolder = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(installation);
        ArgumentNullException.ThrowIfNull(multiplexer);
        ArgumentNullException.ThrowIfNull(readLabels);
        ArgumentNullException.ThrowIfNull(selectDefault);
        if (installation.Version != VerifiedVersion || !await VerifyArchiveAsync(installation, cancellationToken).ConfigureAwait(false))
            return new(CodexDesktopExtensionResultState.Rejected, "desktop.managed-profiles.version-unverified");

        using var resource = typeof(CodexDesktopManagedProfileAttachment).Assembly.GetManifestResourceStream(ResourceName);
        if (resource is null)
            return new(CodexDesktopExtensionResultState.Failed, "desktop.managed-profiles.resource-missing");
        using var reader = new StreamReader(resource);
        var source = (await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false)).ReplaceLineEndings("\n");
        var package = new CodexDesktopExtensionPackage(ExtensionId, new(1, 0), VerifiedVersion, VerifiedVersion, ScriptHash, source)
        {
            RestorePayloadOnReload = false,
            RequiresProfileFolderToolbar = true,
            ProvidesInteraction = true,
        };
        var transport = new CodexDesktopDebugTransport();
        var owner = new WindowsCodexDesktopListenerOwnerResolver();
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromMinutes(3))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (TryReadEndpoint(out var endpoint))
            {
                try
                {
                    var targets = await transport.GetTargetsAsync(endpoint!, cancellationToken).ConfigureAwait(false);
                    var attached = await transport.AttachToProfileFolderRendererAsync(endpoint!, targets, cancellationToken).ConfigureAwait(false);
                    if (attached.Session is { } renderer)
                    {
                        await using var owned = renderer;
                        return await BindAsync(package, installation.Version, renderer, () =>
                            TryReadEndpoint(out var latest) && latest == endpoint, multiplexer, readLabels,
                            selectDefault, openFolder ?? OpenInShell, cancellationToken).ConfigureAwait(false);
                    }
                }
                catch (Exception exception) when (!cancellationToken.IsCancellationRequested &&
                    exception is HttpRequestException or OperationCanceledException)
                { }
            }
            await Task.Delay(TimeSpan.FromMilliseconds(550), cancellationToken).ConfigureAwait(false);
        }
        return new(CodexDesktopExtensionResultState.Rejected, "desktop.managed-profiles.renderer-unavailable");

        bool TryReadEndpoint(out CodexDesktopDebugEndpoint? endpoint) =>
            CodexDesktopDebugEndpoint.TryReadManagedProfile(userDataDirectory, installation.ExecutablePath,
                processId, startedAt, owner, out endpoint);
    }

    private static async Task<CodexDesktopExtensionResult> BindAsync(CodexDesktopExtensionPackage package, Version version,
        CodexDesktopCdpSession renderer, Func<bool> verifyOwner, CodexAppServerMultiplexer mux,
        Func<IReadOnlyList<CodexManagedConnectionLabel>> readLabels, Action<Guid, long> selectDefault,
        Action<string> openFolder, CancellationToken cancellationToken)
    {
        var host = new CodexDesktopExtensionHost(new Dictionary<string, string>(StringComparer.Ordinal) { [ExtensionId] = ScriptHash });
        var result = await host.InstallOrUpdateAsync(package, version, renderer, cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded) return result;

        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(275));
        var nonce = Guid.NewGuid().ToString("N");
        var page = 0;
        var message = string.Empty;
        string? tickPayload = null;
        Guid? connection = null;
        View? view = null;
        Guid? draftProfile = null;
        var drafts = new Dictionary<string, Guid>(StringComparer.Ordinal);
        DefaultsDialog? defaults = null;
        Dictionary<Guid, CodexManagedConnectionLabel> labels = [];
        var refreshed = DateTimeOffset.MinValue;
        var published = DateTimeOffset.MinValue;
        try
        {
            do
            {
                if (!verifyOwner()) break;
                var desktop = mux.GetDesktopStatus();
                if (!desktop.Initialized || desktop.ConnectionId is not { } currentConnection) continue;
                if (connection != currentConnection)
                {
                    connection = currentConnection;
                    nonce = Guid.NewGuid().ToString("N");
                    view = null;
                    draftProfile = null;
                    drafts.Clear();
                    defaults = null;
                    tickPayload = null;
                    message = string.Empty;
                }
                var input = await ReadInteractionAsync(renderer, cancellationToken).ConfigureAwait(false);
                if (Property(input, "connected").ValueKind != JsonValueKind.True) continue;
                var admission = mux.ReadAdmission();
                var requestedView = ReadView(Property(input, "context"));
                if (view != requestedView)
                {
                    view = requestedView;
                    draftProfile = view is { ThreadId: null } && drafts.TryGetValue(view.Key, out var pinned) ? pinned : null;
                    defaults = null;
                    message = string.Empty;
                    try { ApplyView(mux, connection.Value, admission, view, draftProfile); }
                    catch (CodexMultiplexerException)
                    {
                        view = null;
                        continue;
                    }
                }

                if (DateTimeOffset.UtcNow - refreshed >= TimeSpan.FromSeconds(2) || labels.Count == 0)
                {
                    labels = readLabels().Where(label => label.ProfileId != Guid.Empty)
                        .ToDictionary(label => label.ProfileId);
                    refreshed = DateTimeOffset.UtcNow;
                }
                var request = Property(input, "request");
                if (request.ValueKind == JsonValueKind.Object)
                {
                    try
                    {
                        if (ReadString(request, "nonce") != nonce || !Property(request, "revision").TryGetInt64(out var expected) ||
                            expected != admission.Revision)
                            throw new CodexMultiplexerException("The connection list changed. Select again.");
                        var profile = ReadGuid(request, "profile");
                        if (profile is null && Property(request, "profile").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
                            throw new CodexMultiplexerException("The selected connection is invalid.");
                        switch (ReadString(request, "kind"))
                        {
                            case "page":
                                var requested = Property(request, "page");
                                if (requested.TryGetInt32(out var targetPage) && targetPage >= 0) page = targetPage;
                                break;
                            case "default":
                                selectDefault(RequireChoice(profile, admission, labels), expected);
                                break;
                            case "draft":
                                var draft = RequireView(request, view);
                                if (draft.ThreadId is not null)
                                    throw new CodexMultiplexerException("This composer already owns a native chat.");
                                draftProfile = profile is null ? null : RequireChoice(profile, admission, labels);
                                ApplyView(mux, connection.Value, admission, view, draftProfile);
                                if (draftProfile is { } pin)
                                {
                                    if (drafts.Count >= 16) drafts.Remove(drafts.Keys.First());
                                    drafts[draft.Key] = pin;
                                }
                                else drafts.Remove(draft.Key);
                                break;
                            case "defaults":
                                var composed = ReadString(request, "scope") == "chat";
                                var defaultsView = composed ? RequireView(request, view) : null;
                                var defaultsOwner = defaultsView is null ? admission.DefaultProfileId :
                                    ResolveOwner(mux, defaultsView, draftProfile, admission.DefaultProfileId);
                                if (defaultsOwner is not { } settingsProfile)
                                    throw new CodexMultiplexerException("The selected view has no connection defaults.");
                                var editable = await mux.ReadManagedDefaultsAsync(settingsProfile, defaultsView?.ThreadId,
                                    admission.Revision, composed, cancellationToken).ConfigureAwait(false);
                                defaults = new(mux.IssueDefaultsTicket(connection.Value, editable, composed), editable);
                                break;
                            case "close-defaults":
                                defaults = null;
                                break;
                            case "files":
                                var scoped = ReadString(request, "scope") switch
                                {
                                    "global" => admission.DefaultProfileId,
                                    "chat" => ResolveOwner(mux, RequireView(request, view), draftProfile, admission.DefaultProfileId),
                                    _ => null,
                                };
                                OpenProfileFolder(mux, scoped, openFolder);
                                break;
                            case "replace":
                                var existing = RequireView(request, view).ThreadId ??
                                    throw new CodexMultiplexerException("The active composer has no chat to move.");
                                var target = RequireChoice(profile, admission, labels);
                                await mux.ReplaceIdleThreadConnectionAsync(existing, target, expected, cancellationToken).ConfigureAwait(false);
                                break;
                            default:
                                throw new CodexMultiplexerException("The requested profile action is unsupported.");
                        }
                        message = string.Empty;
                    }
                    catch (CodexMultiplexerException exception) { message = exception.Message; }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
                    {
                        message = "The selected profile action is unavailable.";
                    }
                    admission = mux.ReadAdmission();
                }
                if (defaults is not null && defaults.View.AdmissionRevision != admission.Revision) defaults = null;
                var selectable = labels.Values.Where(label =>
                        admission.Profiles.GetValueOrDefault(label.ProfileId, CodexMultiplexerAvailability.Disabled) ==
                        CodexMultiplexerAvailability.Enabled)
                    .OrderBy(label => label.Label, StringComparer.CurrentCultureIgnoreCase).ThenBy(label => label.ProfileId).ToArray();
                page = Math.Min(page, Math.Max(0, (selectable.Length - 1) / PageSize));
                var chat = view is null ? null : ResolveOwner(mux, view, draftProfile, admission.DefaultProfileId);
                var chatLabel = Label(chat);
                if (chat is { } selected && admission.Profiles.GetValueOrDefault(selected, CodexMultiplexerAvailability.Disabled) is { } availability)
                {
                    if (availability == CodexMultiplexerAvailability.Draining) chatLabel = AppendState(chatLabel, "Draining", "Завершает работу");
                    if (availability == CodexMultiplexerAvailability.Disabled) chatLabel = AppendState(chatLabel, "Unavailable", "Недоступно");
                }
                var payload = JsonSerializer.SerializeToElement(new
                {
                    nonce,
                    revision = admission.Revision,
                    page,
                    total = selectable.Length,
                    more = (page + 1) * PageSize < selectable.Length,
                    profiles = selectable.Skip(page * PageSize).Take(PageSize)
                        .Select(label => new { id = label.ProfileId, label = Sanitize(label.Label), label.Api, label.Available }),
                    defaultId = admission.DefaultProfileId,
                    defaultLabel = Label(admission.DefaultProfileId),
                    chatId = chat,
                    chatLabel,
                    draftProfile,
                    viewKey = view?.Key,
                    threadId = view?.ThreadId,
                    busy = view?.ThreadId is { } thread && mux.GetExecution(thread) is not null,
                    chatConfiguration = chat is { } chatProfile ? mux.ReadRevisionStatus(chatProfile)?.State.ToString() : null,
                    defaultConfiguration = admission.DefaultProfileId is { } defaultProfile ? mux.ReadRevisionStatus(defaultProfile)?.State.ToString() : null,
                    defaults = defaults is null ? null : new
                    {
                        defaults.Ticket,
                        label = Label(defaults.View.ProfileId),
                        model = defaults.View.Settings.Model,
                        effort = defaults.View.Settings.ReasoningEffort,
                        models = defaults.View.Models.Where(model => !model.Hidden).OrderByDescending(model => model.Model == defaults.View.Settings.Model)
                            .Take(30).Select(model => new
                            {
                                model.Model,
                                label = Sanitize(model.DisplayName),
                                model.DefaultEffort,
                                efforts = model.Efforts.Select(option => option.Effort).Take(12)
                            }),
                    },
                    message,
                }, JsonSerializerOptions.Web);
                var serialized = payload.GetRawText();
                if (serialized != tickPayload || DateTimeOffset.UtcNow - published > TimeSpan.FromSeconds(3))
                {
                    var update = await host.UpdatePayloadAsync(ExtensionId, payload, renderer, cancellationToken).ConfigureAwait(false);
                    if (update.Succeeded)
                    {
                        published = DateTimeOffset.UtcNow;
                        tickPayload = serialized;
                    }
                }
            } while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false));
        }
        finally
        {
            mux.SetDesktopThread(null);
            using var detach = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try { await host.RemoveAsync(ExtensionId, renderer, detach.Token).ConfigureAwait(false); }
            catch (Exception exception) when (exception is IOException or InvalidOperationException or
                System.Net.WebSockets.WebSocketException or OperationCanceledException)
            { }
        }
        return result;

        string? Label(Guid? id) => id is { } value && labels.TryGetValue(value, out var item) ? Sanitize(item.Label) : null;
    }

    private static async Task<JsonElement> ReadInteractionAsync(CodexDesktopCdpSession renderer, CancellationToken token)
    {
        var response = await renderer.SendCommandAsync("Runtime.evaluate",
            new { expression = ReadInteraction, returnByValue = true, awaitPromise = false, userGesture = false }, token)
            .ConfigureAwait(false);
        var value = Property(Property(Property(response, "result"), "result"), "value");
        return value.ValueKind == JsonValueKind.Object && value.GetRawText().Length <= 1024 ? value : default;
    }

    private static void ApplyView(CodexAppServerMultiplexer mux, Guid connection, CodexMultiplexerAdmission admission,
        View? view, Guid? draftProfile)
    {
        if (view?.ThreadId is { } id && mux.FindThreadOwner(id) is null)
        {
            mux.SetDesktopThread(null);
            return;
        }
        mux.SetDesktopComposer(connection, admission.Revision, view?.ThreadId, draftProfile);
    }

    private static View? ReadView(JsonElement value)
    {
        if (ReadString(value, "key") is not { Length: > 0 and <= 48 } key ||
            key.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('_' or '-')))
            return null;
        var id = ReadGuid(value, "threadId");
        return Property(value, "threadId").ValueKind == JsonValueKind.Null || id is not null ? new(key, id) : null;
    }

    private static View RequireView(JsonElement request, View? current)
    {
        if (current is null || ReadString(request, "viewKey") != current.Key ||
            ReadGuid(request, "threadId") != current.ThreadId)
            throw new CodexMultiplexerException("The chat changed. Open the selector again.");
        return current;
    }

    private static Guid? ResolveOwner(CodexAppServerMultiplexer mux, View view, Guid? draftProfile, Guid? defaultProfile) =>
        view.ThreadId is { } thread ? mux.FindThreadOwner(thread)?.ProfileId : draftProfile ?? defaultProfile;

    private static Guid RequireChoice(Guid? profile, CodexMultiplexerAdmission admission,
        Dictionary<Guid, CodexManagedConnectionLabel> labels)
    {
        if (profile is not { } id || !labels.TryGetValue(id, out var label) || !label.Available ||
            admission.Profiles.GetValueOrDefault(id, CodexMultiplexerAvailability.Disabled) != CodexMultiplexerAvailability.Enabled)
            throw new CodexMultiplexerException("The selected connection is unavailable.");
        return id;
    }

    private static void OpenProfileFolder(CodexAppServerMultiplexer mux, Guid? profileId, Action<string> openFolder)
    {
        if (profileId is not { } id || mux.GetProfileFiles(id) is not { } files)
            throw new CodexMultiplexerException("The selected view has no connection folder.");
        files.EnsureConfiguration();
        openFolder(files.DirectoryPath);
    }

    private static void OpenInShell(string directory)
    {
        using var process = Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true });
    }

    private static string Sanitize(string value) =>
        new(value.Where(character => !char.IsControl(character)).Take(96).ToArray());

    private static string AppendState(string? label, string english, string russian) =>
        $"{label ?? "Codex"} · {(System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ru" ? russian : english)}";

    private static async Task<bool> VerifyArchiveAsync(CodexDesktopInstallation installation, CancellationToken token)
    {
        if (!new CodexDesktopDiscovery().IsVerifiedInstallation(installation)) return false;
        var path = Path.Combine(Path.GetDirectoryName(installation.ExecutablePath)!, "resources", "app.asar");
        await using var file = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(file, token).ConfigureAwait(false)) == ArchiveHash;
    }

    private sealed record View(string Key, Guid? ThreadId);
    private sealed record DefaultsDialog(string Ticket, CodexManagedDefaultsView View);
}
