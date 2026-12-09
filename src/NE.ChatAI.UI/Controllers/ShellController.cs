using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using NE.ChatAI.Hosting;
using NE.ChatAI.Settings;
using NE.ChatAI.Storage;

namespace NE.ChatAI.Controllers;

/// <summary>Base controller shared by every page: side drawers for generation settings and chats/cards, plus upload helpers.</summary>
internal abstract partial class ShellController : UIControllerBase
{
    public const string AppName = "NE.ChatAI";
    public const string DefaultUserName = "User";
    public const byte MessageSurfaceOpacity = 160;

    private static readonly UIThemeColor MessageSurface = UIThemeColor.Create(
        UIThemeDefaults.LightPalette.Background.WithOpacity(MessageSurfaceOpacity),
        UIThemeDefaults.DarkPalette.Background.WithOpacity(MessageSurfaceOpacity)
    );

    private readonly Lock _changeSync = new();
    private ChatActivity? _activity;
    private ControllerOrigin? _origin;
    private DataChangeKind _pendingChanges;
    private bool _changePostScheduled;
    private Action? _unsubscribeData;
    private bool _justInitialized;

    [RecursiveMember]
    public partial UIThemeColor? ChatSurface { get; set; }

    [RecursiveMember]
    public partial double BackgroundDim { get; set; } = AppSettings.DefaultBackgroundDim;

    [RecursiveMember]
    public partial string BackgroundPreviewText { get; set; } = string.Empty;

    protected ChatActivity Activity => _activity ??= Context.Services.GetRequiredService<ChatActivity>();

    protected ControllerOrigin Origin => _origin ??= Context.Services.GetRequiredService<ControllerOrigin>();

    protected virtual bool IsGenerating => Activity.IsAnyGenerating;

    protected IDisposable TrackWriteOrigin()
        => DataFolder.BeginOriginScope(Origin);

    protected sealed override async Task OnInitializeAsync(CancellationToken cancellationToken)
    {
        _ = Activity;
        _ = Origin;
        BackgroundPreviewText = Context.Translate("chatai.background.preview.text") ?? string.Empty;
        AppSettings settings = await Data.ReadSettingsAsync(cancellationToken).ConfigureAwait(false);
        ApplyChatSurface(settings.MessageBackground);
        BackgroundDim = Math.Clamp(settings.BackgroundDim, 0, 1);
        await LoadPresetsAsync(runtimeActive: false, cancellationToken).ConfigureAwait(false);
        await LoadChatsAsync(cancellationToken, runtimeActive: false).ConfigureAwait(false);
        _justInitialized = true;
    }

    protected override async Task OnAttachedAsync(UINavigationRequest navigation, CancellationToken cancellationToken)
    {
        EnsureDataSubscription();
        BackgroundPreviewText = Context.Translate("chatai.background.preview.text") ?? string.Empty;

        if (_justInitialized)
        {
            _justInitialized = false;
            ShowCards();
            OnCardsLoaded();
            await OnProfileLoadedAsync(_profile, runtimeActive: true, cancellationToken).ConfigureAwait(false);

            if (_profile?.Connection is { Address: not null } connection)
                Context.Runtime.Start(lifetime => DescribeModelAsync(connection, lifetime));

            return;
        }

        AppSettings settings = await Data.ReadSettingsAsync(cancellationToken).ConfigureAwait(false);
        ApplyChatSurface(settings.MessageBackground);
        BackgroundDim = Math.Clamp(settings.BackgroundDim, 0, 1);
        await LoadGenerationAsync(cancellationToken).ConfigureAwait(false);
        await LoadChatsAsync(cancellationToken).ConfigureAwait(false);
    }

    private void EnsureDataSubscription()
    {
        if (_unsubscribeData is not null)
            return;

        _ = Origin;
        DataFolder data = Data;
        data.Changed += OnDataFolderChanged;
        _unsubscribeData = () => data.Changed -= OnDataFolderChanged;
    }

    private void OnDataFolderChanged(object? sender, DataChangedEventArgs e)
    {
        if (ReferenceEquals(e.Origin, _origin))
            return;

        var schedule = false;

        lock (_changeSync)
        {
            _pendingChanges |= e.Kind;

            if (!_changePostScheduled)
            {
                _changePostScheduled = true;
                schedule = true;
            }
        }

        if (!schedule)
            return;

        try
        {
            Context.Runtime.Post(FlushPendingChangesAsync);
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
        {
            lock (_changeSync)
                _changePostScheduled = false;
        }
    }

    private async Task FlushPendingChangesAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            DataChangeKind kind;

            lock (_changeSync)
            {
                kind = _pendingChanges;
                _pendingChanges = DataChangeKind.None;

                if (kind == DataChangeKind.None)
                {
                    _changePostScheduled = false;
                    return;
                }
            }

            try
            {
                await ApplyExternalChangesAsync(kind, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                lock (_changeSync)
                    _changePostScheduled = false;

                return;
            }
        }
    }

    private async Task ApplyExternalChangesAsync(DataChangeKind kind, CancellationToken cancellationToken)
    {
        if ((kind & (DataChangeKind.Settings | DataChangeKind.Presets)) != 0)
        {
            AppSettings settings = await Data.ReadSettingsAsync(cancellationToken).ConfigureAwait(false);
            await Context.Runtime.InvokeAsync(() =>
            {
                ApplyChatSurface(settings.MessageBackground);
                BackgroundDim = Math.Clamp(settings.BackgroundDim, 0, 1);
            }, cancellationToken).ConfigureAwait(false);
            await LoadGenerationAsync(cancellationToken).ConfigureAwait(false);
        }

        if ((kind & (DataChangeKind.Settings | DataChangeKind.Cards | DataChangeKind.Chats)) != 0)
            await LoadChatsPanelAsync(cancellationToken).ConfigureAwait(false);

        await OnExternalDataChangedAsync(kind, cancellationToken).ConfigureAwait(false);
    }

    protected virtual Task OnExternalDataChangedAsync(DataChangeKind kind, CancellationToken cancellationToken)
        => Task.CompletedTask;

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _unsubscribeData?.Invoke();
            _unsubscribeData = null;
            _activity?.Clear(this);
        }

        base.Dispose(disposing);
    }

    protected override Task OnLanguageChangedAsync(string language, CancellationToken cancellationToken)
    {
        BackgroundPreviewText = Context.Translate("chatai.background.preview.text") ?? string.Empty;

        return base.OnLanguageChangedAsync(language, cancellationToken);
    }

    protected virtual void ApplyChatSurface(bool enabled)
        => ChatSurface = enabled ? MessageSurface : null;

    protected async Task<(byte[] Content, string? ContentType)?> TakePictureAsync(PictureSlot picture, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(picture);

        if (picture.TakeUpload() is not string selectionId)
            return null;

        UIUploadSelection selection = await Context.Uploads.GetSelectionAsync(Context.Handle, selectionId, cancellationToken).ConfigureAwait(false);

        if (selection.Files.Length == 0)
            return null;

        UIUploadedFile file = await Context.Uploads.OpenAsync(Context.Handle, selection.Files[0].FileId, cancellationToken: cancellationToken).ConfigureAwait(false);

        await using (file.ConfigureAwait(false))
        {
            using MemoryStream content = new();

            await file.Content.CopyToAsync(content, cancellationToken).ConfigureAwait(false);

            return (content.ToArray(), file.Metadata.ContentType);
        }
    }

    protected async Task<List<(string FileName, byte[] Content, string? ContentType)>> ReadUploadedPicturesAsync(string? selectionId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(selectionId))
            return [];

        UIUploadSelection selection = await Context.Uploads.GetSelectionAsync(Context.Handle, selectionId, cancellationToken).ConfigureAwait(false);
        List<(string FileName, byte[] Content, string? ContentType)> files = [with(selection.Files.Length)];

        for (var i = 0; i < selection.Files.Length; i++)
        {
            UIUploadFile entry = selection.Files[i];

            if (entry.Size is <= 0 or > Views.PictureFields.MaxBackgroundBytes)
                continue;

            UIUploadedFile opened = await Context.Uploads.OpenAsync(Context.Handle, entry.FileId, cancellationToken: cancellationToken).ConfigureAwait(false);

            await using (opened.ConfigureAwait(false))
            {
                using MemoryStream content = new();
                await opened.Content.CopyToAsync(content, cancellationToken).ConfigureAwait(false);
                files.Add((entry.FileName, content.ToArray(), opened.Metadata.ContentType));
            }
        }

        return files;
    }

    protected static UICommandResult Notify(string key, UIColorStyle style)
        => UICommandResult.Ok([new ShowNotificationEffect(key, style)]);

    protected static UICommandResult Notify(UIPhrase message, UIColorStyle style)
        => UICommandResult.Ok([new ShowNotificationEffect(message, style)]);
}
