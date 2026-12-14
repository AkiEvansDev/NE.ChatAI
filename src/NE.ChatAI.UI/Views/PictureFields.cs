using System;
using System.Linq.Expressions;
using NE.ChatAI.Controllers;

namespace NE.ChatAI.Views;

internal static class PictureFields
{
    public const long MaxBackgroundBytes = 16 * 1024 * 1024;

    private const string GalleryAccept = ".webp,.png,.jpg,.jpeg,image/webp,image/png,image/jpeg";
    private const double PreviewHeight = 180;
    private const double PreviewColumnWidth = 480;
    private const double PreviewAvatarSize = 40;

    public static StackPanelComponent Background<TSource>(string title, string hint, Expression<Func<TSource, PictureSlot>> slot, string save, string remove, Expression<Func<TSource, object?>>? author = null, Expression<Func<TSource, object?>>? avatar = null, string? dimSliderId = null, string? blurSliderId = null)
    {
        RecursivePath path = RecursivePath.FromExpression(slot);
        ImageInputComponent picker = new ImageInputComponent()
            .SetVariant(UIImageInputVariant.Picture)
            .SetMaxFileSize(MaxBackgroundBytes)
            .SetHeight(UILayoutLength.Absolute(PreviewHeight))
            .BindValue(path.AppendProperty(nameof(PictureSlot.Value)))
            .BindSelectionId(path.AppendProperty(nameof(PictureSlot.Upload)))
            .OnChange(save);
        _ = picker.HiddenWhen(picker);

        return UILayout.Stack(4,
            UIForm.Field(
                UILayout.Stack(2,
                    new TextComponent().SetTitle(title).AsCaption().Muted(),
                    new ContainerComponent()
                        .AddChild(picker.SetPlacement(1, 1, 24, 1))
                        .AddChild(CreatePreview(path, picker, author, avatar, dimSliderId, blurSliderId)
                            .ShownWhen(picker)
                            .SetPlacement(1, 1, 24, 1)
                        )
                ),
                hint
            ),
            UIButtons.Link("chatai.background.remove")
                .SetSize(UISize.Small)
                .SetHorizontalAlignment(UIAlignment.Start)
                .OnClick(remove)
                .ShownWhen(picker)
        );
    }

    private static SurfaceComponent CreatePreview<TSource>(RecursivePath path, ImageInputComponent picker, Expression<Func<TSource, object?>>? author, Expression<Func<TSource, object?>>? avatar, string? dimSliderId, string? blurSliderId)
    {
        ImageComponent avatarImage = new ImageComponent()
            .SetAltText("chatai.chat.avatar")
            .SetShape(UIShape.Circle)
            .SetWidth(UILayoutLength.Absolute(PreviewAvatarSize));

        if (avatar is not null)
            _ = avatarImage.BindSource(avatar);

        TextComponent speaker = new TextComponent().AsSubtitle();
        _ = author is not null ? speaker.BindTitle(author).AsContent(TextComponent.TitleProperty) : speaker.SetTitle("chatai.settings.role.character");

        SurfaceComponent surface = new SurfaceComponent()
            .SetSurface(UISurfaceStyle.Background)
            .SetBackgroundImageFit(UIImageFit.Cover)
            .BindBackgroundImage(path.AppendProperty(nameof(PictureSlot.Value)))
            .BindBackgroundImageDim<ShellController>(static x => x.BackgroundDim)
            .BindBackgroundImageBlur<ShellController>(static x => x.BackgroundBlur)
            .SetPadding(UIThickness.Symmetric(24, 0))
            .SetBorderRadius(UICornerRadius.Uniform(8))
            .SetHeight(UILayoutLength.Absolute(PreviewHeight))
            .SetWidth(UILayoutLength.Fill())
            .SetClickable(true)
            .InteractOn(EventNames.Click, new OpenPickerEffect(picker))
            .SetContent(new ContainerComponent()
                .SetPadding(UIThickness.Symmetric(16, 16))
                .SetHeight(UILayoutLength.Fill())
                .SetWidth(UILayoutLength.Fill())
                .SetMaxWidth(UILayoutLength.Absolute(PreviewColumnWidth))
                .SetHorizontalAlignment(UIAlignment.Center)
                .SetColumn(1, UIGridUnit.Auto())
                .AddChild(UILayout.Stack(2,
                        avatarImage,
                        new TextComponent()
                            .SetTitle("42")
                            .AsCaption()
                            .Muted()
                            .SetHorizontalAlignment(UIAlignment.Center)
                    )
                    .SetMargin(UIThickness.All(0, 0, 12, 0))
                    .SetVerticalAlignment(UIAlignment.Center)
                    .SetPlacement(1, 1, 1, 1)
                )
                .AddChild(UILayout.Stack(2,
                        speaker,
                        ChatView.StyleMessageMarkdown(new MarkdownDisplayComponent().BindText<ShellController>(static x => x.BackgroundPreviewText))
                    )
                    .SetVerticalAlignment(UIAlignment.Center)
                    .SetPlacement(2, 1, 23, 1)
                )
            );

        if (dimSliderId is not null)
            _ = surface.InteractCopyValue(dimSliderId, ISurfaceComponent.BackgroundImageDimProperty);

        if (blurSliderId is not null)
            _ = surface.InteractCopyValue(blurSliderId, ISurfaceComponent.BackgroundImageBlurProperty);

        return surface;
    }

    public static StackPanelComponent Gallery<TSource>(string searchId, string description, string emptyTitle, Expression<Func<TSource, object?>> selectionId, string uploadCommand, Expression<Func<TSource, object?>> items, string replaceCommand, string actionCommand)
    {
        FileInputComponent uploadPicker = new FileInputComponent()
            .SetAccept(GalleryAccept)
            .SetMultiple(true)
            .SetMaxFileSize(MaxBackgroundBytes)
            .BindSelectionId(selectionId)
            .OnChange(uploadCommand)
            .SetVisibility(UIVisibility.Collapsed);

        return UILayout.Stack(12,
            UIText.Note(description),
            new TextInputComponent(searchId)
                .SetSearch()
                .SetDebounceMilliseconds(200)
                .AddTrailingAction(UIIconButtons.New()
                    .SetTooltip("chatai.gallery.upload")
                    .InteractOn(EventNames.Click, new OpenPickerEffect(uploadPicker))
                ),
            uploadPicker,
            new ItemsViewComponent()
                .SetVerticalScroll(UIScrollMode.Disabled)
                .SetLayoutType(UIItemsLayoutType.Wrap)
                .BindItems(items)
                .FilterBy<GalleryItem>(searchId, IInputComponent.ValueProperty, static x => x.Tooltip)
                .SetSpacing(12)
                .ConfigureDefaultEmptyTemplate(empty => empty.SetTitle(emptyTitle).SetTitleWrap(true))
                .SetTemplate(CreateGalleryTile(replaceCommand, actionCommand))
        );
    }

    private static StackPanelComponent CreateGalleryTile(string replaceCommand, string actionCommand)
    {
        TextComponent captionText = UIText.Caption()
            .Muted()
            .SetTextAlignment(UITextAlignment.Center)
            .SetWrapMode(UITextWrapMode.NoWrap)
            .BindTitle<GalleryItem>(static x => x.CopyText, UIBindingScope.Relative)
            .BindTooltip<GalleryItem>(static x => x.Tooltip, UIBindingScope.Relative)
            .SetTooltipPlain(true)
            .AsContent(TextComponent.TitleProperty, ITooltipComponent.TooltipProperty);

        FileInputComponent replacePicker = new FileInputComponent()
            .SetAccept(GalleryAccept)
            .SetMaxFileSize(MaxBackgroundBytes)
            .BindSelectionId<GalleryItem>(static x => x.ReplaceSelectionId, UIBindingScope.Relative)
            .OnChange(replaceCommand, UIAction.ArgCurrentItemKey("imageId"))
            .SetVisibility(UIVisibility.Collapsed);

        MenuComponent contextMenu = new MenuComponent()
            .SetItems([
                new MenuItem { Id = ShellController.GalleryReplaceAction, Title = "chatai.gallery.replace", Icon = UIStandardAction.Upload.Icon },
                new MenuItem { Id = ShellController.GalleryTagAction, Title = "chatai.gallery.tag", Icon = AppIcons.Outline(AppIcons.Tags) },
                new MenuItem { Id = ShellController.GalleryCopyAction, Title = "chatai.gallery.copy-id", Icon = UIStandardAction.Copy.Icon },
                new MenuItem { Id = "gallery-delete-separator", Kind = UIMenuItemKind.Separator },
                UIMenuItems.Delete(ShellController.GalleryDeleteAction)
            ])
            .OnItemClick(ShellController.GalleryReplaceAction, new OpenPickerEffect(replacePicker))
            .OnItemClick(ShellController.GalleryCopyAction, CopyToClipboardEffect.ValueOf(captionText))
            .OnItemClick(ShellController.GalleryCopyAction, new ShowNotificationEffect("chatai.copied", UIColorStyle.Success))
            .OnItemClick(actionCommand, UIAction.ArgCurrentItemKey("action"), UIAction.ArgParent<GalleryItem>("imageId", static x => x.Id));

        ImageComponent image = new ImageComponent()
            .BindSource<GalleryItem>(static x => x.Preview, UIBindingScope.Relative)
            .BindAltText<GalleryItem>(static x => x.CopyText, UIBindingScope.Relative)
            .AsContent(ImageComponent.AltTextProperty)
            .SetBorderRadius(UICornerRadius.Uniform(8))
            .SetAspectRatio(UIAspectRatio.Square)
            .SetFit(UIImageFit.Cover)
            .SetWidth(UILayoutLength.Fill())
            .OnClickShowImage(amongRows: true);

        return UILayout.Stack(4, image, captionText, replacePicker)
            .SetMinWidth(UILayoutLength.Absolute(0))
            .SetContextMenu(contextMenu)
            .SetPlacement(1, 1, 12, 1, sm: UIGridPlacement.At(1, 1, 8, 1), md: UIGridPlacement.At(1, 1, 6, 1), xl: UIGridPlacement.At(1, 1, 4, 1));
    }
}
