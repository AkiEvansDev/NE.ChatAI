using System;
using System.Linq.Expressions;
using NE.ChatAI.Controllers;

namespace NE.ChatAI.Views;

internal static class ProfileView
{
    private const double AvatarSize = 92;

    public static UIDialog CreateDialog()
        => CardEditor.CreateDialog(ShellController.ProfileDialogKey, "chatai.profile.title",
            CardEditor.Scroll(
                UILayout.Stack(12,
                    CardEditor.CreateHead(),
                    new SelectComponent()
                        .SetTitle("chatai.character.blueprint")
                        .BindOptions<ShellController>(static x => x.CardBlueprintOptions)
                        .BindValue<ShellController>(static x => x.CardBlueprintId)
                        .OnChange(nameof(ShellController.ChangeProfileBlueprintAsync))
                        .BindVisibility<ShellController>(static x => x.ProfileBlueprintPickerVisibility),
                    UIForm.Row(
                        CardEditor.PersonaField("chatai.character.persona.hint"),
                        CardEditor.WorldField("chatai.character.world.hint")
                    ),
                    UILayout.Ends(
                        UIText.Note("chatai.profile.editor.hint"),
                        UIButtons.Ghost("chatai.profile.randomize", AppIcons.Outline(AppIcons.Randomize))
                            .SetSize(UISize.Small)
                            .OnClick(nameof(ShellController.RandomizeProfileFormAsync))
                    ).BindVisibility<ShellController>(static x => x.ProfileConfiguredVisibility),
                    CreateUnconfiguredBanner(),
                    CreateFieldsList(static x => x.CardProfileFields).BindVisibility<ShellController>(static x => x.ProfileConfiguredVisibility),
                    CreatePreviewFold().BindVisibility<ShellController>(static x => x.ProfileConfiguredVisibility)
                )
            )
        );

    public static UIDialog CreateStartDialog()
        => UIDialogs.Fill(
            ShellController.BlueprintStartDialogKey,
            "chatai.profile.new-name",
            CreateDialogShell(
                UILayout.Stack(12,
                    new SelectComponent()
                        .SetTitle("chatai.blueprint.select")
                        .BindOptions<ShellController>(static x => x.StartBlueprintOptions)
                        .BindValue<ShellController>(static x => x.StartBlueprintId)
                        .OnChange(nameof(ShellController.SelectStartBlueprint))
                        .BindVisibility<ShellController>(static x => x.ProfileBlueprintPickerVisibility),
                    CreateStartHead(),
                    UIForm.Row(
                        UIForm.Field(new SelectComponent()
                                .SetTitle("chatai.persona.title")
                                .BindOptions<ShellController>(static x => x.StartPersonaOptions)
                                .BindValue<ShellController>(static x => x.StartPersonaId),
                            "chatai.character.persona.hint"
                        ),
                        UIForm.Field(new SelectComponent()
                                .SetTitle("chatai.card.world")
                                .BindOptions<ShellController>(static x => x.StartWorldOptions)
                                .BindValue<ShellController>(static x => x.StartWorldId),
                            "chatai.character.world.hint"
                        )
                    ),
                    CreateUnconfiguredBanner(),
                    CreateFieldsList(static x => x.StartProfileFields).BindVisibility<ShellController>(static x => x.ProfileConfiguredVisibility),
                    CreatePreviewFold().BindVisibility<ShellController>(static x => x.ProfileConfiguredVisibility)
                ),
                UILayout.Ends(
                    UIButtons.Ghost("chatai.profile.randomize", AppIcons.Outline(AppIcons.Randomize))
                        .SetHorizontalAlignment(UIAlignment.Start)
                        .OnClick(nameof(ShellController.RandomizeProfileFormAsync))
                        .BindVisibility<ShellController>(static x => x.ProfileConfiguredVisibility),
                    UIButtons.Primary("chatai.card.create")
                        .OnClickShowingLoading(nameof(ShellController.ConfirmBlueprintStartAsync))
                )
            ),
            width: UIColumnWidth.Wide,
            trailing:
            [
                UIText.Caption()
                    .Muted()
                    .SetTitleWrap(false)
                    .SetVerticalAlignment(UIAlignment.Center)
                    .SetMargin(UIThickness.All(0, 0, 4, 0))
                    .BindTitle<ShellController>(static x => x.StartTokens)
            ]
        );

    private static ContainerComponent CreateDialogShell(IVisualComponent body, ContainerComponent footer)
        => new ContainerComponent()
            .SetHeight(UILayoutLength.Fill())
            .SetRow(1, UIGridUnit.Star())
            .AddRow(UIGridUnit.Auto())
            .AddChild(CardEditor.Scroll(body).SetPlacement(1, 1, 24, 1))
            .AddChild(footer
                .SetMargin(UIThickness.All(0, 12, 0, 0))
                .SetPlacement(1, 2, 24, 1)
            );

    private static ContainerComponent CreateStartHead()
        => new ContainerComponent()
            .SetColumn(1, UIGridUnit.Auto())
            .AddChild(new StackPanelComponent()
                .SetAlignWithFieldBoxes(UIFieldBoxAlignment.Medium)
                .SetMargin(UIThickness.All(0, 0, 24, 0))
                .SetPlacement(1, 1, 1, 1)
                .AddChild(new ImageInputComponent()
                    .SetVariant(UIImageInputVariant.Avatar)
                    .SetCrop(UIImageCrop.Circle)
                    .SetCropSize(ShellController.AvatarSize)
                    .SetMaxFileSize(ShellController.MaxAvatarBytes)
                    .SetWidth(UILayoutLength.Absolute(AvatarSize))
                    .SetHeight(UILayoutLength.Absolute(AvatarSize))
                    .BindValue<ShellController>(static x => x.StartAvatar.Value)
                    .BindSelectionId<ShellController>(static x => x.StartAvatar.Upload)
                    .OnChange(nameof(ShellController.SelectStartAvatarAsync))
                )
            )
            .AddChild(UILayout.Stack(10,
                    CreateNameInput(
                        static x => x.StartProfileName,
                        nameof(ShellController.UpdateStartProfileName),
                        showRandomButton: true
                    ),
                    new MultiSelectComponent()
                        .SetVariant(UIMultiSelectVariant.Badges)
                        .SetTitle("chatai.card.tags")
                        .SetPlaceholder("chatai.card.tags.placeholder")
                        .BindOptions<ShellController>(static x => x.CardTagOptions)
                        .BindValue<ShellController>(static x => x.CardTags)
                        .OnChange(nameof(ShellController.SaveTagsAsync))
                        .AddTrailingAction(UIButtons.Icon(AppIcons.Outline(AppIcons.Tags), "chatai.tags.title").InteractOn(EventNames.Click, new OpenDialogEffect(ShellController.TagsDialogKey)))
                )
                .SetPlacement(2, 1, 23, 1)
            );

    private static TextInputComponent CreateNameInput(Expression<Func<ShellController, object?>> property, string onChangeCommand, bool showRandomButton)
    {
        TextInputComponent input = new TextInputComponent()
            .SetTitle("chatai.card.name")
            .BindValue(property)
            .OnChange(onChangeCommand);

        if (showRandomButton)
        {
            _ = input.AddTrailingAction(UIButtons.Icon(AppIcons.Outline(AppIcons.Randomize), "chatai.profile.randomize")
                .SetSize(UISize.Small)
                .BindVisibility<ShellController>(static x => x.StartNameRandomVisibility)
                .OnClick(nameof(ShellController.RandomizeStartName))
            );
        }

        return input;
    }

    private static CardComponent CreateUnconfiguredBanner()
        => UICard.Create(
            "chatai.blueprint.empty.title",
            "chatai.blueprint.empty.hint",
            UIButtons.Outline("chatai.nav.blueprint", AppIcons.Outline(AppIcons.Blueprint))
                .SetUrl(AppRoutes.Blueprint)
                .SetHorizontalAlignment(UIAlignment.Start)
        ).BindVisibility<ShellController>(static x => x.ProfileUnconfiguredVisibility);

    private static ItemsViewComponent CreateFieldsList(Expression<Func<ShellController, object?>> items)
        => new ItemsViewComponent()
            .SetVerticalScroll(UIScrollMode.Disabled)
            .SetLayoutType(UIItemsLayoutType.Wrap)
            .SetSpacing(12)
            .SetShowEmptyTemplate(false)
            .BindItems(items)
            .SetTemplate(CreateFieldRow());

    private static StackPanelComponent CreateFieldRow()
    {
        TextComponent sectionHeading = UIText.Subtitle()
            .BindTitle<ProfileFieldItem>(static x => x.SectionTitle, UIBindingScope.Relative)
            .AsContent(TextComponent.TitleProperty)
            .SetMargin(UIThickness.All(0, 6, 0, 0))
            .BindVisibility<ProfileFieldItem>(static x => x.SectionVisibility, UIBindingScope.Relative);

        TextInputComponent valueInput = new TextInputComponent()
            .BindTitle<ProfileFieldItem>(static x => x.Title, UIBindingScope.Relative)
            .BindPlaceholder<ProfileFieldItem>(static x => x.Placeholder, UIBindingScope.Relative)
            .AsContent(TextInputComponent.TitleProperty, TextInputComponent.PlaceholderProperty)
            .BindValue<ProfileFieldItem>(static x => x.TextValue, UIBindingScope.Relative)
            .OnChange(nameof(ShellController.UpdateProfileFieldAsync))
            .AddTrailingAction(UIButtons.Icon(AppIcons.Outline(AppIcons.Randomize), "chatai.profile.randomize")
                .SetSize(UISize.Small)
                .BindVisibility<ProfileFieldItem>(static x => x.RandomVisibility, UIBindingScope.Relative)
                .OnClick(nameof(ShellController.RandomizeProfileFieldAsync), UIAction.ArgCurrentItemKey("fieldKey"))
            )
            .BindVisibility<ProfileFieldItem>(static x => x.ValueVisibility, UIBindingScope.Relative);

        SelectComponent singleSelect = new SelectComponent()
            .BindTitle<ProfileFieldItem>(static x => x.Title, UIBindingScope.Relative)
            .AsContent(SelectComponent.TitleProperty)
            .BindOptions<ProfileFieldItem>(static x => x.Options, UIBindingScope.Relative)
            .BindValue<ProfileFieldItem>(static x => x.SelectedOption, UIBindingScope.Relative)
            .OnChange(nameof(ShellController.UpdateProfileFieldAsync))
            .BindVisibility<ProfileFieldItem>(static x => x.SingleVisibility, UIBindingScope.Relative);

        MultiSelectComponent multiSelect = new MultiSelectComponent()
            .BindTitle<ProfileFieldItem>(static x => x.Title, UIBindingScope.Relative)
            .AsContent(MultiSelectComponent.TitleProperty)
            .SetPlaceholder("chatai.profile.multi.placeholder")
            .BindOptions<ProfileFieldItem>(static x => x.Options, UIBindingScope.Relative)
            .BindValue<ProfileFieldItem>(static x => x.SelectedOptions, UIBindingScope.Relative)
            .OnChange(nameof(ShellController.UpdateProfileFieldAsync))
            .BindVisibility<ProfileFieldItem>(static x => x.MultiVisibility, UIBindingScope.Relative);

        ItemsViewComponent paramList = new ItemsViewComponent()
            .SetVerticalScroll(UIScrollMode.Disabled)
            .SetSpacing(8)
            .SetShowEmptyTemplate(false)
            .BindItems<ProfileFieldItem>(static x => x.Params, UIBindingScope.Relative)
            .SetTemplate(new TextInputComponent()
                .BindTitle<ProfileParamItem>(static x => x.Title, UIBindingScope.Relative)
                .BindPlaceholder<ProfileParamItem>(static x => x.Placeholder, UIBindingScope.Relative)
                .AsContent(TextInputComponent.TitleProperty, TextInputComponent.PlaceholderProperty)
                .BindValue<ProfileParamItem>(static x => x.Value, UIBindingScope.Relative)
                .OnChange(nameof(ShellController.UpdateProfileFieldAsync))
            )
            .BindVisibility<ProfileFieldItem>(static x => x.ParamsVisibility, UIBindingScope.Relative);

        TextAreaComponent customInput = new TextAreaComponent()
            .SetRows(2)
            .SetPlaceholder("chatai.profile.custom.placeholder")
            .BindValue<ProfileFieldItem>(static x => x.CustomNote, UIBindingScope.Relative)
            .OnChange(nameof(ShellController.UpdateProfileFieldAsync))
            .BindVisibility<ProfileFieldItem>(static x => x.CustomVisibility, UIBindingScope.Relative);

        return UILayout.Stack(6,
                sectionHeading,
                valueInput,
                singleSelect,
                multiSelect,
                paramList,
                customInput
            )
            .SetPlacement(1, 1, 24, 1)
            .BindPlacement<ProfileFieldItem>(static x => x.Placement, UIBindingScope.Relative);
    }

    private static ExpanderComponent CreatePreviewFold()
        => UIPage.Fold("chatai.profile.preview", false,
            SettingsEditors.MacroInput("chatai.profile.preview", 10, expandable: true)
                .SetIsReadOnly(true)
                .BindValue<ShellController>(static x => x.ProfilePreview)
        );
}
