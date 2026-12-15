using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using NE.ChatAI.Controllers;

namespace NE.ChatAI.Views;

internal static class ChatsPanel
{
    // Matches a card's name (24px) plus one row of tag badges (16px) and 4px bottom optical balance, keeping rows uniform with or without tags.
    private const double AvatarSize = 44;
    private const double HeaderAvatarSize = 34;
    public const string SearchId = "chatai-card-search";
    public const string ChatSearchId = "chatai-chat-search";
    public const string TagFilterId = "chatai-tag-filter";
    private const string ListSwitchId = "chatai-list-switch";

    public static ContainerComponent CreateHeading()
        => UILayout.Panes<ShellController>(
            UIText.Subtitle("chatai.panel.chats").SetVerticalAlignment(UIAlignment.Center),
            CreateCharacterTitle(),
            static x => x.ChatsPanes,
            stacked: true
        );

    private static StackPanelComponent CreateCharacterTitle()
        => UILayout.Row(8,
                UIIconButtons.Back().SetSize(UISize.Small).SetVerticalAlignment(UIAlignment.Center).OnClick(nameof(ShellController.ShowCharacterList)),
                Avatar<ShellController>(static x => x.PanelCharacter.Avatar, UIBindingScope.Root, HeaderAvatarSize, lazy: false),
                new TextComponent()
                    .BindTitle<ShellController>(static x => x.PanelCharacter.Name)
                    .BindTooltip<ShellController>(static x => x.PanelCharacter.Name)
                    .SetTooltipPlain(true)
                    .AsContent(TextComponent.TitleProperty, ITooltipComponent.TooltipProperty)
                    .AsSubtitle()
                    .SetVerticalAlignment(UIAlignment.Center)
            )
            .SetMinHeight(UILayoutLength.Absolute(HeaderAvatarSize))
            .SetGlyphEdge(UIAlignment.Start);

    private static ImageComponent Avatar<TSource>(Expression<Func<TSource, object?>> source, UIBindingScope scope, double size = AvatarSize, bool lazy = true)
    {
        ImageComponent image = new ImageComponent()
            .BindSource(source, scope)
            .SetAltText("chatai.chat.avatar")
            .SetShape(UIShape.Circle)
            .SetWidth(UILayoutLength.Absolute(size))
            .SetVerticalAlignment(UIAlignment.Center);

        return lazy ? image : image.SetLazy(false);
    }

    public static ButtonGroupComponent CreateSubheader()
        => new ButtonGroupComponent(ListSwitchId)
            .SetSize(UISize.Small)
            .SetWidth(UILayoutLength.Fill())
            .SetMargin(UIThickness.All(0, -6, 0, 0))
            .SetItems([
                new ButtonItem { Id = ShellController.CharactersList, Title = "chatai.chats.characters" },
                new ButtonItem { Id = ShellController.PersonasList, Title = "chatai.chats.personas" },
                new ButtonItem { Id = ShellController.WorldsList, Title = "chatai.chats.worlds" },
                new ButtonItem { Id = ShellController.ProfilesList, Title = "chatai.chats.profiles" }
            ])
            .BindSelectedKey<ShellController>(static x => x.PanelList, mode: UIBindingMode.OneWay)
            .OnItemClick(nameof(ShellController.SwitchList), UIAction.ArgCurrentItemKey("list"))
            .BindVisibility<ShellController>(static x => x.ChatsPanes.ListVisibility);

    public static ContainerComponent CreateBody()
        => UILayout.Panes<ShellController>(CreateLists(), CreateCharacterChats(), static x => x.ChatsPanes, stacked: true);

    private static StackPanelComponent CreateLists()
        => UILayout.Stack(10,
            CreateSearch(),
            CreateList("chatai-character-list", ShellController.CharactersList, static x => x.CharacterRows, static x => x.CharactersEmpty, showEdit: true)
                .OnItemClick(nameof(ShellController.OpenCharacterAsync), UIAction.ArgCurrentItemKey("characterId")),
            CreateList("chatai-persona-list", ShellController.PersonasList, static x => x.PersonaRows, static x => x.PersonasEmpty, showEdit: false)
                .OnItemClick(nameof(ShellController.OpenPersonaAsync), UIAction.ArgCurrentItemKey("personaId")),
            CreateList("chatai-world-list", ShellController.WorldsList, static x => x.WorldRows, static x => x.WorldsEmpty, showEdit: false)
                .OnItemClick(nameof(ShellController.OpenWorldAsync), UIAction.ArgCurrentItemKey("worldId")),
            CreateList("chatai-profile-list", ShellController.ProfilesList, static x => x.ProfileRows, static x => x.ProfilesEmpty, showEdit: true)
                .OnItemClick(nameof(ShellController.OpenProfileAsync), UIAction.ArgCurrentItemKey("profileId"))
        );

    private static TextInputComponent CreateSearch()
        => new TextInputComponent(SearchId)
            .SetSearch()
            .SetDebounceMilliseconds(200)
            .AddTrailingAction(CreateTagFilter())
            .AddTrailingAction(UIIconButtons.New().OnClick(nameof(ShellController.AskCreateCard)));

    private static MultiSelectComponent CreateTagFilter()
        => new MultiSelectComponent(TagFilterId)
            .SetVariant(UIMultiSelectVariant.Button)
            .SetIcon(UIStandardAction.Filter.Icon)
            .SetTooltip(UIStandardAction.Filter.Title)
            .SetPopupPlacement(UIPopupPlacement.BottomEnd)
            .ConfigureDefaultEmptyTemplate(empty => empty.SetTitle("chatai.tags.none").SetTitleWrap(true))
            .BindOptions<ShellController>(static x => x.TagFilterOptions)
            .BindValue<ShellController>(static x => x.TagFilter);

    private static ItemsViewComponent CreateList(string id, string listKey, Expression<Func<ShellController, object?>> rows, Expression<Func<ShellController, object?>> empty, bool showEdit)
        => new ItemsViewComponent(id)
            .SetVerticalScroll(UIScrollMode.Disabled)
            .SetRowHoverable(true)
            .SetRowBleed(true)
            .BindItems(rows)
            .FilterBy<CardRow>(SearchId, IInputComponent.ValueProperty, static x => x.Name)
            .FilterBy<CardRow>(TagFilterId, MultiSelectComponent.ValueProperty, static x => x.Tags, UIComparisonOperator.In)
            .SetSpacing(4)
            .ConfigureDefaultEmptyTemplate(template => template.BindTitle(empty).SetTitleWrap(true))
            .SetTemplate(CreateCardRow(showEdit))
            .ShownWhen(ListSwitchId, ButtonGroupComponent.SelectedKeyProperty, UIComparisonOperator.Equal, listKey);

    private static ContainerComponent CreateCardRow(bool showEdit)
    {
        ButtonComponent delete = UIIconButtons.Delete()
            .SetSize(UISize.Small)
            .OnClick(nameof(ShellController.AskDeletePanelCard), UIAction.ArgCurrentItemKey("cardId"));
        StackPanelComponent actions = showEdit
            ? UILayout.Row(0,
                UIIconButtons.Edit().SetSize(UISize.Small).OnClick(nameof(ShellController.EditPanelCardAsync), UIAction.ArgCurrentItemKey("cardId")),
                delete
            )
            : UILayout.Row(0, delete);

        return new ContainerComponent()
            .SetColumn(1, UIGridUnit.Auto())
            .SetColumn(24, UIGridUnit.Auto())
            .SetPadding(UIThickness.Symmetric(0, 2))
            .AddChild(Avatar<CardRow>(static x => x.Avatar, UIBindingScope.Relative).SetMargin(UIThickness.All(0, 0, 12, 0)).SetPlacement(1, 1, 1, 1))
            .AddChild(UILayout.Stack(0,
                    UILayout.Row(8,
                        new TextComponent().BindTitle<CardRow>(static x => x.Name, UIBindingScope.Relative).AsSubtitle(),
                        CreateActiveBadge<CardRow>(static x => x.ActiveVisibility)
                    ),
                    // Subtitle's 24px line height carries ~5px top leading and ~3px descender air, so 0px gap + 4px bottom margin balances the 16px tag pills against the 44px avatar.
                    new ItemsViewComponent()
                        .SetVerticalScroll(UIScrollMode.Disabled)
                        .BindItems<CardRow>(static x => x.Tags, UIBindingScope.Relative)
                        .SetLayoutType(UIItemsLayoutType.Wrap)
                        .SetSpacing(4)
                        .SetShowEmptyTemplate(false)
                        .SetMargin(UIThickness.All(0, 0, 0, 4))
                        .SetTemplate(CreateTagBadge())
                )
                .SetVerticalAlignment(UIAlignment.Center)
                .SetPlacement(2, 1, 22, 1)
            )
            .AddChild(actions
                .SetVerticalAlignment(UIAlignment.Center)
                .SetPlacement(24, 1, 1, 1)
            );
    }

    private static BadgeComponent CreateActiveBadge<TSource>(Expression<Func<TSource, object?>> visibility)
        => new BadgeComponent()
            .SetTitle("chatai.chats.active")
            .SetVariant(UIBadgeVariant.Success)
            .SetFill(UIBadgeFill.Dot)
            .SetTitleType(UITextAppearance.Caption)
            .SetVerticalAlignment(UIAlignment.Center)
            .BindVisibility(visibility, UIBindingScope.Relative);

    private static BadgeComponent CreateTagBadge()
        => new BadgeComponent()
            .SetVariant(UIBadgeVariant.Surface)
            .SetTitleType(UITextAppearance.Caption)
            .BindTitle<TagBadge>(static x => x.Text, UIBindingScope.Relative)
            .BindColor<TagBadge>(static x => x.Color, UIBindingScope.Relative);

    private static StackPanelComponent CreateCharacterChats()
        => UILayout.Stack(10,
            CreateChatSearch(),
            new ItemsViewComponent("chatai-chat-list")
                .SetVerticalScroll(UIScrollMode.Disabled)
                .SetRowHoverable(true)
                .SetRowBleed(true)
                .BindItems<ShellController>(static x => x.ChatEntries)
                .FilterBy<ChatRow>(ChatSearchId, IInputComponent.ValueProperty, static x => x.Title)
                .SetSpacing(4)
                .ConfigureDefaultEmptyTemplate(static empty => empty.SetTitle("chatai.chats.none").SetTitleWrap(true))
                .SetTemplate(CreateChatRow())
                .OnItemClick(nameof(ShellController.OpenPanelChatAsync), UIAction.ArgCurrentItemKey("chatId"))
        );

    private static TextInputComponent CreateChatSearch()
        => new TextInputComponent(ChatSearchId)
            .SetSearch()
            .SetDebounceMilliseconds(200)
            .BindValue<ShellController>(static x => x.ChatSearch)
            .AddTrailingAction(UIIconButtons.New().OnClick(nameof(ShellController.StartChatAsync)));

    private static ContainerComponent CreateChatRow()
        => new ContainerComponent()
            .SetColumn(24, UIGridUnit.Auto())
            .SetPadding(UIThickness.Symmetric(0, 2))
            .SetMinHeight(UILayoutLength.Absolute(AvatarSize + 4))
            .AddChild(UILayout.Stack(0,
                    UILayout.Row(8,
                            new TextComponent()
                                .AsSubtitle()
                                .SetTitleWrap(false)
                                .SetMinWidth(UILayoutLength.Absolute(0))
                                .BindTitle<ChatRow>(static x => x.Title, UIBindingScope.Relative),
                            CreateActiveBadge<ChatRow>(static x => x.ActiveVisibility)
                        )
                        .SetWrap(false),
                    new TextComponent()
                        .SetWrapMode(UITextWrapMode.NoWrap)
                        .SetDescriptionPlain(true)
                        .BindDescription<ChatRow>(static x => x.Description, UIBindingScope.Relative)
                        .BindVisibility<ChatRow>(static x => x.DescriptionVisibility, UIBindingScope.Relative)
                )
                .SetMinWidth(UILayoutLength.Absolute(0))
                .SetVerticalAlignment(UIAlignment.Center)
                .SetPlacement(1, 1, 23, 1)
            )
            .AddChild(UILayout.Row(0,
                    UIIconButtons.Rename()
                        .SetSize(UISize.Small)
                        .OnClick(nameof(ShellController.AskRenameChat), UIAction.ArgCurrentItemKey("chatId")),
                    UIIconButtons.Delete()
                        .SetSize(UISize.Small)
                        .OnClick(nameof(ShellController.AskDeleteChat), UIAction.ArgCurrentItemKey("chatId"))
                )
                .SetVerticalAlignment(UIAlignment.Center)
                .SetMargin(UIThickness.All(8, 0, 0, 0))
                .SetPlacement(24, 1, 1, 1)
            );

    public static IVisualComponent[] CreateActions()
        =>
        [
            UIButtons.Icon(AppIcons.Outline(AppIcons.Schema), "chatai.nav.schema")
                .SetSize(UISize.Small)
                .SetUrl(AppRoutes.Schema)
                .BindVisibility<ShellController>(static x => x.ChatsPanes.ListVisibility),
            UIIconButtons.Edit()
                .SetSize(UISize.Small)
                .OnClick(nameof(ShellController.EditCharacterAsync))
                .BindVisibility<ShellController>(static x => x.ChatsPanes.DetailVisibility)
        ];

    public static IReadOnlyList<UIDialog> CreateDialogs()
        =>
        [
            UIDialogs.BoundForm<ShellController>(
                ShellController.CreateCardDialogKey,
                static x => x.CreateCardTitle,
                null,
                new TextInputComponent()
                    .SetTitle("chatai.card.name")
                    .BindValue<ShellController>(static x => x.NewCardName, mode: UIBindingMode.OnSubmit),
                UIButtons.Primary("chatai.card.create").OnClick(nameof(ShellController.CreateCardAsync))
            ),
            CharacterView.CreateDialog(),
            PersonaView.CreateDialog(),
            WorldView.CreateDialog(),
            ProfileView.CreateDialog(),
            ProfileView.CreateStartDialog(),
            UIDialogs.Form(
                ShellController.GalleryTagDialogKey,
                "chatai.gallery.tag.title",
                (UIPhrase?)"chatai.gallery.tag.description",
                new TextInputComponent()
                    .SetTitle("chatai.gallery.tag.field")
                    .SetPlaceholder("happy")
                    .AsContent(TextInputComponent.PlaceholderProperty)
                    .SetAutocomplete(UIAutocomplete.Off)
                    .BindValue<ShellController>(static x => x.GalleryTagInput, mode: UIBindingMode.OnSubmit),
                UIButtons.Primary(UIStandardAction.Save).OnClick(nameof(ShellController.SaveGalleryTagAsync))
            ),
            .. CardEditor.CreateTagsDialogs(),
            UIDialogs.BoundConfirm<ShellController>(ShellController.DeleteCharacterDialogKey, "chatai.character.delete.title", static x => x.DeleteCardQuestion, UIStandardAction.Delete.Title, nameof(ShellController.DeletePanelCardAsync)),
            UIDialogs.BoundConfirm<ShellController>(ShellController.DeletePersonaDialogKey, "chatai.persona.delete.title", static x => x.DeleteCardQuestion, UIStandardAction.Delete.Title, nameof(ShellController.DeletePanelCardAsync)),
            UIDialogs.BoundConfirm<ShellController>(ShellController.DeleteWorldDialogKey, "chatai.world.delete.title", static x => x.DeleteCardQuestion, UIStandardAction.Delete.Title, nameof(ShellController.DeletePanelCardAsync)),
            UIDialogs.BoundConfirm<ShellController>(ShellController.DeleteProfileDialogKey, "chatai.profile.delete.title", static x => x.DeleteCardQuestion, UIStandardAction.Delete.Title, nameof(ShellController.DeletePanelCardAsync)),
            UIDialogs.Form(
                ShellController.RenameChatDialogKey,
                "chatai.chat.rename.title",
                (UIPhrase?)"chatai.chat.rename.description",
                new TextInputComponent()
                    .SetTitle("chatai.chat.rename.field")
                    .BindValue<ShellController>(static x => x.RenameChatTitle, mode: UIBindingMode.OnSubmit),
                UIButtons.Primary(UIStandardAction.Save).OnClick(nameof(ShellController.RenamePanelChatAsync))
            ),
            UIDialogs.Confirm(ShellController.DeleteChatDialogKey, "chatai.chat.delete-chat.title", "chatai.chat.delete-chat.question", UIStandardAction.Delete.Title, nameof(ShellController.DeletePanelChatAsync))
        ];
}
