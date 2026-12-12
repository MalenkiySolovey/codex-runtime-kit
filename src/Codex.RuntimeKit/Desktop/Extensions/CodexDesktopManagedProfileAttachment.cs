using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Codex.RuntimeKit.AppServer;
using Codex.RuntimeKit.Configuration;
using Codex.RuntimeKit.Desktop.Compatibility;
using Codex.RuntimeKit.Desktop.DebugTransport;
using Codex.RuntimeKit.Desktop.Discovery;
using Codex.RuntimeKit.Desktop.Renderer;
using static Codex.RuntimeKit.AppServer.CodexMultiplexerProtocol;

namespace Codex.RuntimeKit.Desktop.Extensions;

/// <summary>Secret-free product metadata for one connection in a managed Codex window.</summary>
public sealed record CodexManagedConnectionLabel(Guid ProfileId, string Label, bool Api, bool Available);

/// <summary>Binds a profile selector to one qualified renderer and its already authenticated App Server.</summary>
public sealed class CodexDesktopManagedProfileAttachment
{
    private const string ExtensionId = "ccc.managed-profiles";
    private const string RuntimeEntrySlot = "/* CODEX_MANAGED_PROFILES_RUNTIME_ENTRY */ null";
    private const string ScopeRegistrySlot = "/* CODEX_MANAGED_PROFILES_SCOPE_REGISTRY */ false";
    internal const string TemplateSha256 = "FBD54B4EA2C9AC4C047DF37DD0E29443594EAD2475CBAF0F99594B13DCDBAD62";
    internal const string ResourceName = "Codex.RuntimeKit.Desktop.Extensions.CodexDesktopManagedProfiles.js";
    private const string ActionUnavailable = "The selected profile action is unavailable.";
    private const int PageSize = 32;
    private const string ReadInteraction = $$"""
        (() => {{CodexDesktopRendererVerifier.IsMainLocationExpression}} ?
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
        var recipe = CodexManagedDesktopRecipe.For(installation.Version);
        if (recipe is null || !await VerifyArchivesAsync(installation, recipe, cancellationToken).ConfigureAwait(false))
            return new(CodexDesktopExtensionResultState.Rejected, "desktop.managed-profiles.version-unverified");

        using var resource = typeof(CodexDesktopManagedProfileAttachment).Assembly.GetManifestResourceStream(ResourceName);
        if (resource is null)
            return new(CodexDesktopExtensionResultState.Failed, "desktop.managed-profiles.resource-missing");
        using var reader = new StreamReader(resource);
        var template = (await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false)).ReplaceLineEndings("\n");
        if (CodexDesktopExtensionHost.ComputeSha256(template) != TemplateSha256 ||
            !template.Contains(RuntimeEntrySlot, StringComparison.Ordinal) ||
            !template.Contains(ScopeRegistrySlot, StringComparison.Ordinal))
            return new(CodexDesktopExtensionResultState.Rejected, "desktop.managed-profiles.resource-unverified");
        var source = template.Replace(RuntimeEntrySlot, JsonSerializer.Serialize(recipe.ManagedProfilesRuntimeEntry), StringComparison.Ordinal)
            .Replace(ScopeRegistrySlot, JsonSerializer.Serialize(recipe.UsesComposerScopeRegistry), StringComparison.Ordinal);
        var package = new CodexDesktopExtensionPackage(
            ExtensionId, new(1, 4), installation.Version, installation.Version,
            CodexDesktopExtensionHost.ComputeSha256(source), source)
        {
            RestorePayloadOnReload = false,
            RequiresProfileFolderToolbar = true,
            ProvidesInteraction = true,
        };
        // A cold Work launch can spend the entire renderer discovery window before the native frontend is usable.
        await multiplexer.WaitForDesktopAsync(cancellationToken).ConfigureAwait(false);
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
        var host = new CodexDesktopExtensionHost(new Dictionary<string, string>(StringComparer.Ordinal) { [ExtensionId] = package.Sha256 });
        var result = await host.InstallOrUpdateAsync(package, version, renderer, cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded) return result;

        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(275));
        using var replacementLifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var nonce = Guid.NewGuid().ToString("N");
        var page = 0;
        var message = string.Empty;
        string? tickPayload = null;
        Guid? connection = null;
        View? view = null;
        Guid? draftProfile = null;
        var drafts = new Dictionary<string, Guid>(StringComparer.Ordinal);
        DefaultsReply? defaults = null;
        DefaultsLoad? defaultsLoad = null;
        Task<ReplacementReply>? replacementTask = null;
        ReplacementReply? replacement = null;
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
                    ClearDefaults();
                    replacement = null;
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
                    replacement = null;
                    message = string.Empty;
                    try { ApplyView(mux, connection.Value, admission, view, draftProfile, restoreDraftPin: true); }
                    catch (CodexMultiplexerException)
                    {
                        view = null;
                        continue;
                    }
                }

                if (defaultsLoad is { } load)
                {
                    var current = IsCurrentDefaultsRequest(load.Request, currentConnection, admission.Revision, view);
                    if (!current && !load.Cancellation.IsCancellationRequested)
                        await load.Cancellation.CancelAsync().ConfigureAwait(false);
                    if (load.Completion.IsCompleted)
                    {
                        var reply = await load.Completion.ConfigureAwait(false);
                        if (current && !load.Cancellation.IsCancellationRequested)
                        {
                            ClearDefaults();
                            defaults = reply;
                        }
                        else if (reply.Ticket is { } discarded) mux.DiscardDesktopDefaultsTicket(load.Request.ConnectionId, discarded);
                        load.Cancellation.Dispose();
                        defaultsLoad = null;
                    }
                }

                if (replacementTask is { IsCompleted: true } complete)
                {
                    var reply = await complete.ConfigureAwait(false);
                    replacementTask = null;
                    if (reply.ConnectionId == currentConnection && reply.View == view) replacement = reply;
                }

                if (DateTimeOffset.UtcNow - refreshed >= TimeSpan.FromSeconds(2) || labels.Count == 0)
                {
                    labels = readLabels().Where(label => label.ProfileId != Guid.Empty)
                        .ToDictionary(label => label.ProfileId);
                    refreshed = DateTimeOffset.UtcNow;
                }
                var request = Property(input, "request");
                var selectionHandled = false;
                if (request.ValueKind == JsonValueKind.Object)
                {
                    var kind = ReadString(request, "kind");
                    selectionHandled = kind is "default" or "draft";
                    var requestId = kind is "replace" or "defaults" or "close-defaults" ? ReadGuid(request, "requestId") : null;
                    try
                    {
                        if (ReadString(request, "nonce") != nonce || !Property(request, "revision").TryGetInt64(out var expected) ||
                            expected != admission.Revision)
                            throw new CodexMultiplexerException("The connection list changed. Select again.");
                        var profile = ReadGuid(request, "profile");
                        if (profile is null && Property(request, "profile").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
                            throw new CodexMultiplexerException("The selected connection is invalid.");
                        switch (kind)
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
                                if (draft.DraftId is null)
                                    throw new CodexMultiplexerException("This composer has no verified native draft.");
                                Guid? selectedDraftProfile = profile is null ? null : RequireChoice(profile, admission, labels);
                                ApplyView(mux, connection.Value, admission, view, selectedDraftProfile);
                                draftProfile = selectedDraftProfile;
                                if (draftProfile is { } pin)
                                {
                                    if (drafts.Count >= 16 && !drafts.ContainsKey(draft.Key)) drafts.Remove(drafts.Keys.First());
                                    drafts[draft.Key] = pin;
                                }
                                else drafts.Remove(draft.Key);
                                break;
                            case "defaults":
                                if (requestId is not { } defaultsId || defaultsId == Guid.Empty)
                                    throw new CodexMultiplexerException("The defaults request is invalid.");
                                var defaultsScope = ReadProfileAction(request, view);
                                if (defaultsLoad is not null)
                                    throw new CodexMultiplexerException("Another defaults request is still finishing. Try again.");
                                ClearDefaults();
                                var loadRequest = new DefaultsRequest(currentConnection, admission.Revision, defaultsId,
                                    defaultsScope.Profile, defaultsScope.View);
                                var loadLifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                                defaultsLoad = new(loadRequest, loadLifetime, ReadDefaultsAsync(mux, loadRequest, loadLifetime.Token));
                                break;
                            case "close-defaults":
                                if (defaultsLoad is { } pending && pending.Request.RequestId == requestId)
                                    await pending.Cancellation.CancelAsync().ConfigureAwait(false);
                                if (defaults?.Request.RequestId == requestId) ClearDefaults();
                                break;
                            case "files":
                                var folderScope = ReadProfileAction(request, view);
                                var files = mux.GetDesktopProfileFiles(connection.Value, admission.Revision, folderScope.Profile,
                                    folderScope.View?.ThreadId, folderScope.View?.DraftId, folderScope.View is not null);
                                files.EnsureConfiguration();
                                CodexProfileFiles.ValidateLocalPath(files.DirectoryPath);
                                openFolder(files.DirectoryPath);
                                break;
                            case "replace":
                                if (requestId is not { } id || id == Guid.Empty)
                                    throw new CodexMultiplexerException("The replacement confirmation is invalid.");
                                var confirmedView = RequireView(request, view);
                                var existing = confirmedView.ThreadId ??
                                    throw new CodexMultiplexerException("The active composer has no chat to move.");
                                var target = RequireChoice(profile, admission, labels);
                                if (replacementTask is not null)
                                    throw new CodexMultiplexerException("A confirmed chat replacement is already in progress.");
                                replacement = null;
                                replacementTask = CompleteReplacementAsync(mux, currentConnection, confirmedView, id,
                                    existing, target, expected, replacementLifetime.Token);
                                break;
                            default:
                                throw new CodexMultiplexerException("The requested profile action is unsupported.");
                        }
                        message = string.Empty;
                    }
                    catch (CodexMultiplexerException exception) { ReportFailure(exception.Message); }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
                    {
                        ReportFailure(ActionUnavailable);
                    }
                    admission = mux.ReadAdmission();

                    void ReportFailure(string reason)
                    {
                        if (kind == "replace" && requestId is { } id && view is { } current)
                            replacement = new(currentConnection, current, id, Succeeded: false, reason);
                        else if (kind == "defaults" && requestId is { } failed)
                        {
                            ClearDefaults();
                            defaults = new(new(currentConnection, admission.Revision, failed, Guid.Empty, null), Error: reason);
                        }
                        else
                            message = reason;
                    }
                }
                if (defaults is not null && !IsCurrentDefaultsRequest(defaults.Request, currentConnection, admission.Revision, view))
                    ClearDefaults();
                var selectable = labels.Values.Where(label =>
                        admission.Profiles.GetValueOrDefault(label.ProfileId, CodexMultiplexerAvailability.Disabled) ==
                        CodexMultiplexerAvailability.Enabled)
                    .OrderBy(label => label.Label, StringComparer.CurrentCultureIgnoreCase).ThenBy(label => label.ProfileId).ToArray();
                page = Math.Min(page, Math.Max(0, (selectable.Length - 1) / PageSize));
                var chat = view is null ? null : ResolveOwner(mux, view, draftProfile, admission.DefaultProfileId);
                var chatRevision = chat is { } chatProfile ? mux.ReadRevisionStatus(chatProfile) : null;
                var chatLabel = Label(chat);
                if (chat is { } selected && admission.Profiles.GetValueOrDefault(selected, CodexMultiplexerAvailability.Disabled) is { } availability)
                {
                    if (availability == CodexMultiplexerAvailability.Draining) chatLabel = AppendState(chatLabel, "Draining", "Завершает работу");
                    if (availability == CodexMultiplexerAvailability.Disabled) chatLabel = AppendState(chatLabel, "Unavailable", "Недоступно");
                }
                var nativeDraft = view?.DraftId;
                var startTicket = nativeDraft is null ? null :
                    mux.IssueDesktopDraftStart(currentConnection, admission.Revision, nativeDraft, draftProfile);
                var defaultRevision = admission.DefaultProfileId is { } defaultProfile ? mux.ReadRevisionStatus(defaultProfile) : null;
                var usage = mux.ReadDesktopApiUsageBinding()?.Scope;
                var usageScope = usage is not null && usage.ConnectionId == currentConnection &&
                    usage.AdmissionRevision == admission.Revision && usage.ProfileId == (chat ?? admission.DefaultProfileId) &&
                    labels.GetValueOrDefault(usage.ProfileId) is { Api: true, Available: true } ? usage.Marker : null;
                var defaultsModel = defaults?.View?.Settings.Model;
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
                    usageScope,
                    chatId = chat,
                    chatLabel,
                    draftProfile,
                    draftStart = startTicket is null ? null : new { draftId = nativeDraft, ticket = startTicket },
                    viewKey = view?.Key,
                    threadId = view?.ThreadId,
                    busy = view?.ThreadId is { } thread && mux.GetExecution(thread) is not null,
                    chatConfiguration = chatRevision?.State.ToString(),
                    chatSettingsRevision = chatRevision?.Applied.RevisionId,
                    defaultConfiguration = defaultRevision?.State.ToString(),
                    replacement = replacement is null ? null : new { replacement.RequestId, replacement.Succeeded, replacement.Message },
                    defaults = defaults is null ? null : new
                    {
                        defaults.Request.RequestId,
                        defaults.Ticket,
                        defaults.Error,
                        label = Label(defaults.View?.ProfileId),
                        model = defaultsModel,
                        effort = defaults.View?.Settings.ReasoningEffort,
                        models = defaults.View?.Models.Where(model => !model.Hidden).OrderByDescending(model => model.Model == defaultsModel)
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
                if (selectionHandled || serialized != tickPayload || DateTimeOffset.UtcNow - published > TimeSpan.FromSeconds(3))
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
            await replacementLifetime.CancelAsync().ConfigureAwait(false);
            if (defaultsLoad is { } load)
            {
                using var pending = load.Cancellation;
                await pending.CancelAsync().ConfigureAwait(false);
                if ((await load.Completion.ConfigureAwait(false)).Ticket is { } discarded)
                    mux.DiscardDesktopDefaultsTicket(load.Request.ConnectionId, discarded);
            }
            ClearDefaults();
            if (connection is { } attached) mux.DetachDesktopComposer(attached);
            using var detach = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try { await host.RemoveAsync(ExtensionId, renderer, detach.Token).ConfigureAwait(false); }
            catch (Exception exception) when (exception is IOException or InvalidOperationException or
                System.Net.WebSockets.WebSocketException or OperationCanceledException)
            { }
            if (replacementTask is not null)
            {
                try { await replacementTask.ConfigureAwait(false); }
                catch (OperationCanceledException) when (replacementLifetime.IsCancellationRequested) { }
            }
        }
        return result;

        void ClearDefaults()
        {
            if (defaults?.Ticket is { } ticket) mux.DiscardDesktopDefaultsTicket(defaults.Request.ConnectionId, ticket);
            defaults = null;
        }

        string? Label(Guid? id) => id is { } value && labels.TryGetValue(value, out var item) ? Sanitize(item.Label) : null;
    }

    private static bool IsCurrentDefaultsRequest(DefaultsRequest request, Guid connection, long revision, View? composer) =>
        request.ConnectionId == connection && request.AdmissionRevision == revision && (request.Composer is null || request.Composer == composer);

    private static async Task<DefaultsReply> ReadDefaultsAsync(CodexAppServerMultiplexer mux, DefaultsRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            var (ticket, view) = await mux.OpenDesktopDefaultsAsync(request.ConnectionId, request.AdmissionRevision,
                request.ProfileId, request.Composer?.ThreadId, request.Composer?.DraftId, request.Composer is not null,
                cancellationToken).ConfigureAwait(false);
            return new(request, ticket, view);
        }
        catch (CodexMultiplexerException exception) { return new(request, Error: exception.Message); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or
            OperationCanceledException or System.Net.WebSockets.WebSocketException)
        {
            return new(request, Error: ActionUnavailable);
        }
    }

    private static async Task<ReplacementReply> CompleteReplacementAsync(CodexAppServerMultiplexer mux,
        Guid connectionId, View view, Guid requestId, Guid threadId, Guid target, long revision, CancellationToken token)
    {
        try
        {
            await mux.ReplaceIdleThreadConnectionAsync(threadId, target, revision, token).ConfigureAwait(false);
            return new(connectionId, view, requestId, Succeeded: true, string.Empty);
        }
        catch (CodexMultiplexerException exception)
        {
            return new(connectionId, view, requestId, Succeeded: false, exception.Message);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return new(connectionId, view, requestId, Succeeded: false, ActionUnavailable);
        }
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
        View? view, Guid? draftProfile, bool restoreDraftPin = false)
    {
        if (view?.ThreadId is { } id && mux.FindThreadOwner(id) is null)
        {
            mux.SetDesktopComposer(connection, admission.Revision, null, null);
            return;
        }
        mux.SetDesktopComposer(connection, admission.Revision, view?.ThreadId, draftProfile, view?.DraftId, restoreDraftPin);
    }

    private static View? ReadView(JsonElement value)
    {
        if (ReadString(value, "key") is not { Length: > 0 and <= 48 } key ||
            key.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('_' or '-')))
            return null;
        var id = ReadGuid(value, "threadId");
        if (id is not null && Property(value, "draftId").ValueKind == JsonValueKind.Undefined)
            return new(key, id, null);
        var draft = ReadString(value, "draftId");
        return Property(value, "threadId").ValueKind == JsonValueKind.Null &&
            CodexAppServerMultiplexer.IsDesktopDraftId(draft) && key == "draft-" + draft ? new(key, null, draft) : null;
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

    private static (Guid Profile, View? View) ReadProfileAction(JsonElement request, View? current) =>
        ReadGuid(request, "profile") is { } profile ? ReadString(request, "scope") switch
        {
            "global" => (profile, null),
            "chat" => (profile, RequireView(request, current)),
            _ => throw new CodexMultiplexerException("The profile action has no verified scope."),
        } : throw new CodexMultiplexerException("The profile action has no selected connection.");

    private static void OpenInShell(string directory)
    {
        using var process = Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true });
    }

    private static string Sanitize(string value) =>
        new(value.Where(character => !char.IsControl(character)).Take(96).ToArray());

    private static string AppendState(string? label, string english, string russian) =>
        $"{label ?? "Codex"} · {(System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ru" ? russian : english)}";

    private static async Task<bool> VerifyArchivesAsync(CodexDesktopInstallation installation, CodexManagedDesktopRecipe recipe,
        CancellationToken token)
    {
        if (!new CodexDesktopDiscovery().IsVerifiedInstallation(installation)) return false;
        var resources = Path.Combine(Path.GetDirectoryName(installation.ExecutablePath)!, "resources");
        return await MatchesAsync("app.asar", recipe.AppArchiveSha256).ConfigureAwait(false) &&
            (recipe.WebviewArchiveSha256 is not { } expected || await MatchesAsync("webview.asar", expected).ConfigureAwait(false));

        async Task<bool> MatchesAsync(string name, string expected)
        {
            var path = Path.Combine(resources, name);
            if (!File.Exists(path)) return false;
            CodexProfileFiles.ValidateLocalPath(path);
            await using var file = File.OpenRead(path);
            return Convert.ToHexString(await SHA256.HashDataAsync(file, token).ConfigureAwait(false)) == expected;
        }
    }

    private sealed record View(string Key, Guid? ThreadId, string? DraftId);
    private sealed record DefaultsRequest(Guid ConnectionId, long AdmissionRevision, Guid RequestId, Guid ProfileId, View? Composer);
    private sealed record DefaultsReply(DefaultsRequest Request, string? Ticket = null, CodexManagedDefaultsView? View = null, string? Error = null);
    private sealed record DefaultsLoad(DefaultsRequest Request, CancellationTokenSource Cancellation, Task<DefaultsReply> Completion);
    private sealed record ReplacementReply(Guid ConnectionId, View View, Guid RequestId, bool Succeeded, string Message);
}
