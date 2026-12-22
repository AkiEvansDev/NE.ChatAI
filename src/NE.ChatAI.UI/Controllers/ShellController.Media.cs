using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NE.ChatAI.Characters;

namespace NE.ChatAI.Controllers;

/// <summary>One folded entry in a card editor's accordion list: a greeting of a character or an article of a world.</summary>
internal abstract partial class ShellController
{
    private void ShowCharacterGallery(string cardId, IReadOnlyDictionary<string, string>? imageTags)
        => SyncGallery(CharacterGallery, GalleryPictures.ListCharacter(Data, cardId, imageTags), imageId => Pictures.CharacterGalleryImageOf(cardId, imageId));

    protected static void SyncGallery(RecursiveCollection<GalleryItem> target, IReadOnlyList<GalleryImage> images, Func<string, string?> previewOf)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(images);
        ArgumentNullException.ThrowIfNull(previewOf);

        HashSet<string> kept = [with(StringComparer.Ordinal)];

        for (var i = 0; i < images.Count; i++)
            _ = kept.Add(images[i].Id);

        for (var i = target.Count - 1; i >= 0; i--)
        {
            if (!kept.Contains(target[i].Id))
                _ = target.Remove(target[i].Id);
        }

        for (var i = 0; i < images.Count; i++)
        {
            GalleryImage image = images[i];
            var preview = previewOf(image.Id);
            var tooltip = !string.IsNullOrEmpty(image.Tag) ? $"{image.Tag} · {image.Key}" : image.Key;

            if (target.TryGet(image.Id, out GalleryItem? existing))
            {
                existing.CopyText = image.CopyKey;
                existing.Tooltip = tooltip;
                existing.Tag = image.Tag;
                existing.Preview = preview;

                if (!string.Equals(target[i].Id, image.Id, StringComparison.Ordinal))
                    _ = target.Move(image.Id, i);
            }
            else
            {
                target.Insert(i, GalleryItem.From(image, preview));
            }
        }
    }

    /// <summary>Takes in the picture the field just uploaded, already cropped by the page, as the card's avatar.</summary>
    [UICommand]
    public async Task SaveCardAvatarAsync(CancellationToken cancellationToken)
    {
        using IDisposable originScope = TrackWriteOrigin();

        if (_editingCardId is not string id || await TakePictureAsync(CardAvatar, cancellationToken).ConfigureAwait(false) is not var (content, contentType))
            return;

        var panelVersionBefore = Data.PanelVersion;
        string? listAvatar;

        switch (_editingCardKind)
        {
            case CardKind.Persona:
                await CardPictures.WriteAsync(Data.Personas, id, CardPictures.Avatar, content, contentType, cancellationToken).ConfigureAwait(false);
                CardAvatar.Show(Pictures.PersonaAvatarOf(id));
                listAvatar = Pictures.PersonaThumbnailOf(id);
                break;

            case CardKind.World:
                await CardPictures.WriteAsync(Data.Worlds, id, CardPictures.Avatar, content, contentType, cancellationToken).ConfigureAwait(false);
                CardAvatar.Show(Pictures.WorldAvatarOf(id));
                listAvatar = Pictures.WorldThumbnailOf(id);
                break;

            case CardKind.Profile:
                await CardPictures.WriteAsync(Data.Profiles, id, CardPictures.Avatar, content, contentType, cancellationToken).ConfigureAwait(false);
                CardAvatar.Show(Pictures.ProfileAvatarOf(id));
                listAvatar = Pictures.ProfileThumbnailOf(id);
                break;

            case CardKind.Character:
            default:
                await CardPictures.WriteAsync(Data.Characters, id, CardPictures.Avatar, content, contentType, cancellationToken).ConfigureAwait(false);
                CardAvatar.Show(Pictures.CharacterAvatarOf(id));
                listAvatar = Pictures.CharacterThumbnailOf(id);
                break;
        }

        PatchCardRowAvatar(_editingCardKind, id, listAvatar);
        AdvanceLoadedPanelVersion(panelVersionBefore);
        await OnCardChangedAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Takes in the picture the field just uploaded as the one behind the character's chats.</summary>
    [UICommand]
    public async Task SaveCharacterBackgroundAsync(CancellationToken cancellationToken)
    {
        using IDisposable originScope = TrackWriteOrigin();

        if (_editingCardId is not string id || _editingCardKind != CardKind.Character || await TakePictureAsync(CharacterBackground, cancellationToken).ConfigureAwait(false) is not var (content, contentType))
            return;

        var panelVersionBefore = Data.PanelVersion;
        await CardPictures.WriteAsync(Data.Characters, id, CardPictures.Background, content, contentType, cancellationToken).ConfigureAwait(false);
        CharacterBackground.Show(Pictures.CharacterBackgroundOf(id));
        AdvanceLoadedPanelVersion(panelVersionBefore);
        await OnCardChangedAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Takes the picture away; the character's chats stand on the application's.</summary>
    [UICommand]
    public async Task RemoveCharacterBackgroundAsync(CancellationToken cancellationToken)
    {
        using IDisposable originScope = TrackWriteOrigin();

        if (_editingCardId is not string id || _editingCardKind != CardKind.Character)
            return;

        var panelVersionBefore = Data.PanelVersion;
        CardPictures.Delete(Data.Characters, id, CardPictures.Background);
        CharacterBackground.Show(Pictures.CharacterBackgroundOf(id));
        AdvanceLoadedPanelVersion(panelVersionBefore);
        await OnCardChangedAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Adds every uploaded picture to the open character's gallery under collision-free slugs.</summary>
    [UICommand]
    public async Task UploadCharacterGalleryAsync(CancellationToken cancellationToken)
    {
        using IDisposable originScope = TrackWriteOrigin();
        var selectionId = CharacterGallerySelectionId;
        CharacterGallerySelectionId = null;

        if (_editingCardId is not string id || _editingCardKind != CardKind.Character)
            return;

        List<(string FileName, byte[] Content, string? ContentType)> uploaded = await ReadUploadedPicturesAsync(selectionId, cancellationToken).ConfigureAwait(false);

        if (uploaded.Count == 0)
            return;

        for (var i = 0; i < uploaded.Count; i++)
            _ = await GalleryPictures.WriteCharacterAsync(Data, id, uploaded[i].FileName, uploaded[i].Content, uploaded[i].ContentType, cancellationToken).ConfigureAwait(false);

        await RefreshCharacterGalleryAsync(id, cancellationToken).ConfigureAwait(false);
        await OnCardChangedAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task RefreshCharacterGalleryAsync(string cardId, CancellationToken cancellationToken)
    {
        Character? character = await Data.Characters.ReadAsync(cardId, cancellationToken).ConfigureAwait(false);
        ShowCharacterGallery(cardId, character?.ImageTags);
    }

    /// <summary>Replaces the picture file of <paramref name="imageId"/> in the open character's gallery while preserving its id and assigned tag.</summary>
    [UICommand]
    public async Task ReplaceCharacterGalleryAsync(string imageId, CancellationToken cancellationToken)
    {
        using IDisposable originScope = TrackWriteOrigin();

        if (_editingCardId is not string id || _editingCardKind != CardKind.Character || !CharacterGallery.TryGet(imageId, out GalleryItem? item))
            return;

        List<(string FileName, byte[] Content, string? ContentType)> uploaded = await ReadUploadedPicturesAsync(item.TakeReplaceUpload(), cancellationToken).ConfigureAwait(false);

        if (uploaded.Count == 0)
            return;

        if (await GalleryPictures.ReplaceCharacterAsync(Data, id, imageId, uploaded[0].Content, uploaded[0].ContentType, cancellationToken).ConfigureAwait(false) is not null)
        {
            item.Preview = Pictures.CharacterGalleryImageOf(id, imageId);
            await OnCardChangedAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Dispatches context menu actions on a tile in the open character's gallery.</summary>
    [UICommand]
    public async Task<UICommandResult> CharacterGalleryActionAsync(string action, string imageId, CancellationToken cancellationToken)
    {
        if (_editingCardId is not string id || _editingCardKind != CardKind.Character)
            return UICommandResult.Ok();

        if (action == GalleryTagAction && CharacterGallery.TryGet(imageId, out GalleryItem? item))
            return OpenGalleryTagDialog(isGlobal: false, imageId, item.Tag);

        if (action == GalleryDeleteAction)
        {
            using IDisposable originScope = TrackWriteOrigin();
            await GalleryPictures.DeleteCharacterAsync(Data, id, imageId, cancellationToken).ConfigureAwait(false);
            _ = CharacterGallery.Remove(imageId);
            await OnCardChangedAsync(cancellationToken).ConfigureAwait(false);
        }

        return UICommandResult.Ok();
    }

    protected UICommandResult OpenGalleryTagDialog(bool isGlobal, string imageId, string? currentTag)
    {
        _taggingGlobalGallery = isGlobal;
        _taggingBlueprintId = null;
        _taggingImageId = imageId;
        GalleryTagInput = currentTag ?? string.Empty;

        return UICommandResult.Ok([new OpenDialogEffect(GalleryTagDialogKey)]);
    }

    protected UICommandResult OpenBlueprintGalleryTagDialog(string blueprintId, string imageId, string? currentTag)
    {
        _taggingGlobalGallery = false;
        _taggingBlueprintId = blueprintId;
        _taggingImageId = imageId;
        GalleryTagInput = currentTag ?? string.Empty;

        return UICommandResult.Ok([new OpenDialogEffect(GalleryTagDialogKey)]);
    }

    /// <summary>Saves or clears the alias tag edited in the gallery tag dialog, validating uniqueness across every gallery scope.</summary>
    [UICommand]
    public async Task<UICommandResult> SaveGalleryTagAsync(CancellationToken cancellationToken)
    {
        using IDisposable originScope = TrackWriteOrigin();

        if (_taggingImageId is not string imageId)
            return UICommandResult.Ok([new CloseDialogEffect(GalleryTagDialogKey)]);

        if (_taggingGlobalGallery)
        {
            GalleryTagResult globalResult = await GalleryPictures.SetGlobalTagAsync(Data, imageId, GalleryTagInput, cancellationToken).ConfigureAwait(false);

            if (globalResult.Conflict)
                return Notify("chatai.gallery.tag.exists", UIColorStyle.Warning);

            if (globalResult.Invalid)
                return Notify("chatai.gallery.tag.invalid", UIColorStyle.Warning);

            _taggingImageId = null;
            await OnGlobalGalleryChangedAsync(cancellationToken).ConfigureAwait(false);
            await OnCardChangedAsync(cancellationToken).ConfigureAwait(false);

            return UICommandResult.Ok([new CloseDialogEffect(GalleryTagDialogKey)]);
        }

        if (_taggingBlueprintId is string blueprintId)
        {
            GalleryTagResult bpResult = await GalleryPictures.SetBlueprintTagAsync(Data, blueprintId, imageId, GalleryTagInput, cancellationToken).ConfigureAwait(false);

            if (bpResult.Conflict)
                return Notify("chatai.gallery.tag.exists", UIColorStyle.Warning);

            if (bpResult.Invalid)
                return Notify("chatai.gallery.tag.invalid", UIColorStyle.Warning);

            _taggingBlueprintId = null;
            _taggingImageId = null;
            await OnBlueprintGalleryChangedAsync(blueprintId, cancellationToken).ConfigureAwait(false);
            await OnCardChangedAsync(cancellationToken).ConfigureAwait(false);

            return UICommandResult.Ok([new CloseDialogEffect(GalleryTagDialogKey)]);
        }

        if (_editingCardId is not string cardId || _editingCardKind != CardKind.Character)
            return UICommandResult.Ok([new CloseDialogEffect(GalleryTagDialogKey)]);

        GalleryTagResult charResult = await GalleryPictures.SetCharacterTagAsync(Data, cardId, imageId, GalleryTagInput, cancellationToken).ConfigureAwait(false);

        if (charResult.Conflict)
            return Notify("chatai.gallery.tag.exists", UIColorStyle.Warning);

        if (charResult.Invalid)
            return Notify("chatai.gallery.tag.invalid", UIColorStyle.Warning);

        _taggingImageId = null;
        await RefreshCharacterGalleryAsync(cardId, cancellationToken).ConfigureAwait(false);
        await OnCardChangedAsync(cancellationToken).ConfigureAwait(false);

        return UICommandResult.Ok([new CloseDialogEffect(GalleryTagDialogKey)]);
    }

    protected virtual Task OnGlobalGalleryChangedAsync(CancellationToken cancellationToken)
        => Task.CompletedTask;

    protected virtual Task OnBlueprintGalleryChangedAsync(string blueprintId, CancellationToken cancellationToken)
        => Task.CompletedTask;
}
