using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using NE.ChatAI.Characters;
using NE.ChatAI.Controllers;

namespace NE.ChatAI.Views;

internal sealed class BlueprintView : ShellView, IUIViewDefinition
{
    private const double WideColumnPixels = 1080;

    public static string ViewKey => "chatai.blueprint";

    private static readonly OptionItem[] CategoryKinds =
    [
        new() { Id = nameof(BlueprintCategoryKind.Value), Title = "chatai.blueprint.kind.value" },
        new() { Id = nameof(BlueprintCategoryKind.Variant), Title = "chatai.blueprint.kind.single" },
        new() { Id = nameof(BlueprintCategoryKind.Multi), Title = "chatai.blueprint.kind.multi" }
    ];

    private static readonly OptionItem[] Separators =
    [
        new() { Id = nameof(BlueprintSeparator.Newline), Title = "chatai.blueprint.separator.newline" },
        new() { Id = nameof(BlueprintSeparator.Blankline), Title = "chatai.blueprint.separator.blankline" },
        new() { Id = nameof(BlueprintSeparator.Comma), Title = "chatai.blueprint.separator.comma" },
        new() { Id = nameof(BlueprintSeparator.Space), Title = "chatai.blueprint.separator.space" }
    ];

    protected override string PageTitle => "chatai.nav.blueprint";

    protected override IVisualComponent? CreateHeaderTitle()
        => CreateBlueprintSelect();

    protected override IVisualComponent[] HeaderActions
        =>
        [
            UIButtons.Ghost("chatai.blueprint.markdown", AppIcons.Outline(AppIcons.Prompt))
                .SetSize(UISize.Small)
                .OnClick(nameof(BlueprintController.OpenMarkdownDialog))
        ];

    private static SelectComponent CreateBlueprintSelect()
        => new SelectComponent(BlueprintController.SelectId)
            .SetAccessibleName("chatai.blueprint.select")
            .SetPlaceholder("chatai.blueprint.select")
            .SetWidth(UIResponsive<UILayoutLength>.Create(UILayoutLength.Absolute(200), md: UILayoutLength.Absolute(260), xl: UILayoutLength.Absolute(300)))
            .SetMinWidth(UILayoutLength.Absolute(0))
            .SetVerticalAlignment(UIAlignment.Center)
            .BindOptions<BlueprintController>(static x => x.BlueprintOptions)
            .BindValue<BlueprintController>(static x => x.BlueprintId)
            .OnChange(nameof(BlueprintController.SelectBlueprintAsync))
            .AddTrailingAction(UIIconButtons.New().OnClick(nameof(BlueprintController.CreateBlueprintAsync), UIAction.Arg("copy", false)))
            .AddTrailingAction(UIIconButtons.More()
                .BindItems<BlueprintController>(static x => x.BlueprintActions)
                .OnItemClick(nameof(BlueprintController.BlueprintMenuActionAsync), UIAction.ArgCurrentItemKey("action"))
                .BindVisibility<BlueprintController>(static x => x.EditorVisibility)
            );

    protected override UIResponsive<UIThickness> ContentPadding
        => UIResponsive<UIThickness>.Create(UIThickness.All(12, 4, 12, 16), md: UIThickness.All(24, 8, 24, 24));

    protected override IVisualComponent CreateContent()
        => new ContainerComponent()
            .SetRow(1, UIGridUnit.Star())
            .SetMinHeight(UILayoutLength.Fill())
            .SetPadding(ContentPadding)
            .AddChild(CreateBody()
                .SetHeight(UILayoutLength.Fill())
                .SetWidth(UILayoutLength.Fill())
                .SetMaxWidth(UILayoutLength.Absolute(WideColumnPixels))
                .SetHorizontalAlignment(UIAlignment.Center)
                .SetPlacement(1, 1, 24, 1)
            );

    protected override IVisualComponent CreatePage()
        => CreateBody();

    private static ContainerComponent CreateBody()
        => new ContainerComponent()
            .SetRow(1, UIGridUnit.Star())
            .SetHeight(UILayoutLength.Fill())
            .AddChild(new TabsComponent(BlueprintController.TabsId)
                .SetHeight(UILayoutLength.Fill())
                .BindSelectedKey<BlueprintController>(static x => x.Tab)
                .AddTab(BlueprintController.CategoriesTab, "chatai.blueprint.categories.title", CreateCategoriesTab())
                .AddTab(BlueprintController.TemplateTab, "chatai.blueprint.template.tab", CreateTemplateTab())
                .AddTab(BlueprintController.DescriptionTab, "chatai.character.description", CreateDescriptionTab())
                .AddTab(BlueprintController.GreetingsTab, "chatai.character.greetings", CreateGreetingsTab())
                .AddTab(BlueprintController.ExamplesTab, "chatai.character.examples", CreateExamplesTab())
                .AddTab(BlueprintController.GalleryTab, "chatai.character.gallery", CreateGalleryTab())
                .AddTab(BlueprintController.MoreTab, "chatai.character.more", CreateMoreTab())
                .BindVisibility<BlueprintController>(static x => x.EditorVisibility)
                .SetPlacement(1, 1, 24, 1)
            )
            .AddChild(UIPage.Empty(AppIcons.Outline(AppIcons.Blueprint), "chatai.blueprint.none", "chatai.blueprint.none.hint")
                .SetMargin(UIThickness.All(0, 48, 0, 0))
                .BindVisibility<BlueprintController>(static x => x.EmptyVisibility)
                .SetPlacement(1, 1, 24, 1)
            );

    private static StackPanelComponent CreateCategoriesTab()
        => UILayout.Stack(12,
            new ItemsViewComponent()
                .SetVerticalScroll(UIScrollMode.Disabled)
                .SetSpacing(4)
                .SetShowEmptyTemplate(false)
                .BindItems<BlueprintController>(static x => x.ValidationIssues)
                .SetTemplate(UIText.Caption()
                    .SetTitleColor(UIThemeColor.Danger)
                    .SetWrapMode(UITextWrapMode.Wrap)
                    .BindTitle<BlueprintDiagnosticRow>(static x => x.Message, UIBindingScope.Relative)
                    .AsContent(TextComponent.TitleProperty)
                )
                .BindVisibility<BlueprintController>(static x => x.ValidationVisibility),
            UIText.Note("chatai.blueprint.categories.hint"),
            new TextInputComponent(BlueprintController.CategorySearchId)
                .SetSearch()
                .SetDebounceMilliseconds(200)
                .AddTrailingAction(UIIconButtons.New()
                    .SetTooltip("chatai.blueprint.category.add")
                    .OnClick(nameof(BlueprintController.AddCategoryAsync))
                ),
            new TableComponent("chatai-blueprint-categories")
                .SetVerticalScroll(UIScrollMode.Disabled)
                .SetRowHoverable(true)
                .SetDraggable(true)
                .SetDragHandle(true)
                .SetDragHandlePlacement(UIDragHandlePlacement.Start)
                .BindItems<BlueprintController>(static x => x.Categories)
                .FilterBy<BlueprintCategoryRow>(BlueprintController.CategorySearchId, IInputComponent.ValueProperty, static x => x.SearchText)
                .ConfigureDefaultEmptyTemplate(static empty => empty.SetTitle("chatai.blueprint.categories.none").Muted().SetTitleWrap(true))
                .AddColumn(
                    "chatai.blueprint.category.title",
                    UIText.Body()
                        .SetTitleWrap(false)
                        .BindTitle<BlueprintCategoryRow>(static x => x.Header, UIBindingScope.Relative)
                        .AsContent(TextComponent.TitleProperty),
                    width: UIGridUnit.Star(1)
                )
                .AddColumn(
                    "chatai.blueprint.category.key",
                    UIText.Caption()
                        .Muted()
                        .SetTitleWrap(false)
                        .BindTitle<BlueprintCategoryRow>(static x => x.MacroTag, UIBindingScope.Relative)
                        .AsContent(TextComponent.TitleProperty)
                )
                .AddColumn(
                    "chatai.blueprint.category.kind",
                    UIText.Caption()
                        .Muted()
                        .SetTitleWrap(false)
                        .BindTitle<BlueprintCategoryRow>(static x => x.KindSummary, UIBindingScope.Relative)
                        .AsContent(TextComponent.TitleProperty)
                )
                .AddColumn(
                    "chatai.blueprint.column.details",
                    UIText.Caption()
                        .Muted()
                        .SetTitleWrap(false)
                        .BindTitle<BlueprintCategoryRow>(static x => x.Summary, UIBindingScope.Relative)
                        .AsContent(TextComponent.TitleProperty),
                    width: UIGridUnit.Star(1)
                )
                .AddColumn(
                    UIPhrase.Text(string.Empty),
                    UIIconButtons.Delete()
                        .SetSize(UISize.Small)
                        .SetHorizontalAlignment(UIAlignment.End)
                        .OnClick(nameof(BlueprintController.RemoveCategoryAsync), UIAction.ArgCurrentItemKey("categoryId")),
                    alignment: UITextAlignment.End
                )
                .OnItemClick(nameof(BlueprintController.EditCategory), UIAction.ArgCurrentItemKey("categoryId"))
                .OnItemMoveWithItemKey(nameof(BlueprintController.MoveCategoryAsync), "categoryId", "index")
        );

    private static ContainerComponent CreateTemplateTab()
        => new ContainerComponent()
            .SetHeight(UILayoutLength.Fill())
            .SetRow(1, UIGridUnit.Auto())
            .AddRow(UIGridUnit.Star())
            .AddRow(UIGridUnit.Auto())
            .AddChild(UIText.Note("chatai.blueprint.template.hint")
                .SetMargin(UIThickness.All(0, 0, 0, 12))
                .SetPlacement(1, 1, 24, 1)
            )
            .AddChild(SettingsEditors.MacroInput("chatai.blueprint.template.field", 20, lineNumbers: true)
                .SetHeight(UILayoutLength.Fill())
                .SetMinHeight(UILayoutLength.Absolute(320))
                .SetVerticalAlignment(UIAlignment.Stretch)
                .BindValue<BlueprintController>(static x => x.Template)
                .OnChange(nameof(BlueprintController.SaveBlueprintAsync))
                .SetPlacement(1, 2, 24, 1)
            )
            .AddChild(UIButtons.Outline("chatai.blueprint.template.generate", AppIcons.Outline(AppIcons.Blueprint))
                .OnClick(nameof(BlueprintController.GenerateDefaultTemplateAsync))
                .SetHorizontalAlignment(UIAlignment.Start)
                .SetMargin(UIThickness.All(0, 12, 0, 0))
                .SetPlacement(1, 3, 24, 1)
            );

    private static ContainerComponent CreateDescriptionTab()
        => new ContainerComponent()
            .SetHeight(UILayoutLength.Fill())
            .SetRow(1, UIGridUnit.Star())
            .AddChild(SettingsEditors.MacroInput("chatai.character.description", 20, expandable: true)
                .SetHeight(UILayoutLength.Fill())
                .SetMinHeight(UILayoutLength.Absolute(320))
                .SetVerticalAlignment(UIAlignment.Stretch)
                .BindValue<BlueprintController>(static x => x.BlueprintDescription)
                .OnChange(nameof(BlueprintController.SaveBlueprintAsync))
                .SetPlacement(1, 1, 24, 1)
            );

    private static StackPanelComponent CreateGreetingsTab()
        => UILayout.Stack(10,
            new ItemsViewComponent()
                .SetVerticalScroll(UIScrollMode.Disabled)
                .SetLayoutType(UIItemsLayoutType.Accordion)
                .BindItems<BlueprintController>(static x => x.BlueprintGreetings)
                .ConfigureDefaultEmptyTemplate(static empty => empty.SetTitle("chatai.character.greetings.none").SetTitleWrap(true))
                .SetTemplate(CardEditor.Fold<GreetingItem>(nameof(BlueprintController.RemoveBlueprintGreetingAsync), "greetingId",
                        SettingsEditors.GreetingInput(12)
                            .SetAppearance(UIInputAppearance.Ghost)
                            .SetPlaceholder("chatai.character.greeting.placeholder")
                            .BindValue<GreetingItem>(static x => x.Text, UIBindingScope.Relative)
                            .OnChange(nameof(BlueprintController.SaveBlueprintAsync))
                            .SetMargin(UIThickness.All(-16, -11, -16, -16))
                    )
                ),
            UIButtons.Ghost("chatai.character.greeting.add", UIStandardAction.Add.Icon)
                .OnClick(nameof(BlueprintController.AddBlueprintGreeting))
                .SetHorizontalAlignment(UIAlignment.Start)
        );

    private static ContainerComponent CreateExamplesTab()
        => new ContainerComponent()
            .SetHeight(UILayoutLength.Fill())
            .SetRow(1, UIGridUnit.Star())
            .AddRow(UIGridUnit.Auto())
            .AddChild(SettingsEditors.MacroInput("chatai.character.example-messages", 16, lineNumbers: true)
                .SetHeight(UILayoutLength.Fill())
                .SetMinHeight(UILayoutLength.Absolute(320))
                .SetVerticalAlignment(UIAlignment.Stretch)
                .BindValue<BlueprintController>(static x => x.BlueprintExampleMessages)
                .OnChange(nameof(BlueprintController.SaveBlueprintAsync))
                .SetPlacement(1, 1, 24, 1)
            )
            .AddChild(UIText.Note("chatai.character.example-messages.hint")
                .SetMargin(UIThickness.All(0, 4, 0, 0))
                .SetPlacement(1, 2, 24, 1)
            );

    private static StackPanelComponent CreateGalleryTab()
        => PictureFields.Gallery<BlueprintController>(
            BlueprintController.GallerySearchId,
            "chatai.gallery.character.description",
            "chatai.gallery.none",
            static x => x.BlueprintGallerySelectionId,
            nameof(BlueprintController.UploadBlueprintGalleryAsync),
            static x => x.BlueprintGallery,
            nameof(BlueprintController.ReplaceBlueprintGalleryAsync),
            nameof(BlueprintController.BlueprintGalleryActionAsync)
        );

    private static StackPanelComponent CreateMoreTab()
        => UILayout.Stack(12,
            PictureFields.Background<BlueprintController>("chatai.character.background", "chatai.character.background.hint", static x => x.BlueprintBackground, nameof(BlueprintController.SaveBlueprintBackgroundAsync), nameof(BlueprintController.RemoveBlueprintBackgroundAsync), static x => x.BlueprintName),
            BlueprintArea("chatai.character.authors-note", static x => x.BlueprintAuthorsNote, 4, hint: "chatai.character.authors-note.hint"),
            BlueprintArea("chatai.character.post-history", static x => x.BlueprintPostHistoryInstructions, 8, hint: "chatai.character.post-history.hint")
        );

    private static IVisualComponent BlueprintArea(string title, Expression<Func<BlueprintController, object?>> property, int rows, bool expandable = false, string? hint = null)
    {
        CodeInputComponent field = SettingsEditors.MacroInput(title, rows, expandable: expandable)
            .BindValue(property)
            .OnChange(nameof(BlueprintController.SaveBlueprintAsync));

        return hint is null ? field : UIForm.Field(field, hint);
    }

    protected override IReadOnlyList<UIDialog> CreatePageDialogs()
        =>
        [
            CreateCategoryDialog(),
            CreateOptionDialog(),
            CreateMarkdownDialog(),
            UIDialogs.BoundForm<BlueprintController>(
                BlueprintController.RenameDialogKey,
                static x => x.RenameDialogTitle,
                null,
                new TextInputComponent()
                    .SetTitle("chatai.settings.name")
                    .BindValue<BlueprintController>(static x => x.RenameName, mode: UIBindingMode.OnSubmit),
                UIButtons.Primary("chatai.settings.rename")
                    .BindTitle<BlueprintController>(static x => x.RenameDialogAction)
                    .OnClick(nameof(BlueprintController.RenameAsync))
            ),
            UIDialogs.BoundConfirm<BlueprintController>(BlueprintController.DeleteDialogKey, "chatai.blueprint.delete.title", static x => x.DeleteQuestion, UIStandardAction.Delete.Title, nameof(BlueprintController.DeleteAsync))
        ];

    private static UIDialog CreateCategoryDialog()
        => UIDialogs.Fill(
            BlueprintController.CategoryDialogKey,
            "chatai.blueprint.category.dialog",
            CardEditor.Scroll(
                UILayout.Stack(12,
                    UIForm.Row(
                        new TextInputComponent()
                            .SetTitle("chatai.blueprint.category.title")
                            .BindValue<BlueprintController>(static x => x.EditingTitle)
                            .OnChange(nameof(BlueprintController.SaveEditingCategoryAsync)),
                        new TextInputComponent()
                            .SetTitle("chatai.blueprint.category.key")
                            .SetPlaceholder("chatai.blueprint.category.key.placeholder")
                            .BindValue<BlueprintController>(static x => x.EditingKey)
                            .OnChange(nameof(BlueprintController.SaveEditingCategoryAsync)),
                        new SelectComponent()
                            .SetTitle("chatai.blueprint.category.kind")
                            .SetOptions(CategoryKinds)
                            .BindValue<BlueprintController>(static x => x.EditingKind)
                            .OnChange(nameof(BlueprintController.SaveEditingCategoryAsync))
                    ),
                    UIForm.Row(
                        new TextInputComponent()
                            .SetTitle("chatai.blueprint.category.section")
                            .BindValue<BlueprintController>(static x => x.EditingSection)
                            .OnChange(nameof(BlueprintController.SaveEditingCategoryAsync)),
                        new TextInputComponent()
                            .SetTitle("chatai.blueprint.category.group")
                            .SetPlaceholder("chatai.blueprint.category.group.placeholder")
                            .BindValue<BlueprintController>(static x => x.EditingGroup)
                            .OnChange(nameof(BlueprintController.SaveEditingCategoryAsync)),
                        new TextInputComponent()
                            .SetTitle("chatai.blueprint.category.when")
                            .SetPlaceholder("chatai.blueprint.when.placeholder")
                            .BindValue<BlueprintController>(static x => x.EditingWhen)
                            .OnChange(nameof(BlueprintController.SaveEditingCategoryAsync))
                    ),
                    new SwitchComponent()
                        .SetTitle("chatai.blueprint.category.required")
                        .SetDescription("chatai.blueprint.category.required.hint")
                        .BindValue<BlueprintController>(static x => x.EditingRequired)
                        .OnChange(nameof(BlueprintController.SaveEditingCategoryAsync)),
                    new SwitchComponent()
                        .SetTitle("chatai.blueprint.category.custom")
                        .SetDescription("chatai.blueprint.category.custom.hint")
                        .BindValue<BlueprintController>(static x => x.EditingCustom)
                        .OnChange(nameof(BlueprintController.SaveEditingCategoryAsync))
                        .BindVisibility<BlueprintController>(static x => x.EditingOptionsVisibility),
                    UILayout.Stack(12,
                            UIForm.Row(
                                new TextInputComponent()
                                    .SetTitle("chatai.blueprint.value.default")
                                    .BindValue<BlueprintController>(static x => x.EditingDefaultValue)
                                    .OnChange(nameof(BlueprintController.SaveEditingCategoryAsync)),
                                new TextInputComponent()
                                    .SetTitle("chatai.blueprint.value.placeholder")
                                    .BindValue<BlueprintController>(static x => x.EditingPlaceholder)
                                    .OnChange(nameof(BlueprintController.SaveEditingCategoryAsync))
                            ),
                            UIForm.Row(
                                new TextInputComponent()
                                    .SetTitle("chatai.blueprint.value.template")
                                    .SetPlaceholder("chatai.blueprint.value.template.placeholder")
                                    .BindValue<BlueprintController>(static x => x.EditingValueTemplate)
                                    .OnChange(nameof(BlueprintController.SaveEditingCategoryAsync)),
                                new TextInputComponent()
                                    .SetTitle("chatai.blueprint.value.random")
                                    .BindValue<BlueprintController>(static x => x.EditingRandomPool)
                                    .OnChange(nameof(BlueprintController.SaveEditingCategoryAsync))
                            )
                        )
                        .BindVisibility<BlueprintController>(static x => x.EditingValueVisibility),
                    UIForm.Row(
                            new SelectComponent()
                                .SetTitle("chatai.blueprint.multi.separator")
                                .SetOptions(Separators)
                                .BindValue<BlueprintController>(static x => x.EditingSeparator)
                                .OnChange(nameof(BlueprintController.SaveEditingCategoryAsync)),
                            new NumberInputComponent()
                                .SetTitle("chatai.blueprint.multi.min")
                                .SetShowStepper(true)
                                .SetMin(0)
                                .SetMax(32)
                                .SetStep(1)
                                .BindValue<BlueprintController>(static x => x.EditingRandomMin)
                                .OnChange(nameof(BlueprintController.SaveEditingCategoryAsync)),
                            new NumberInputComponent()
                                .SetTitle("chatai.blueprint.multi.max")
                                .SetShowStepper(true)
                                .SetMin(0)
                                .SetMax(32)
                                .SetStep(1)
                                .BindValue<BlueprintController>(static x => x.EditingRandomMax)
                                .OnChange(nameof(BlueprintController.SaveEditingCategoryAsync))
                        )
                        .BindVisibility<BlueprintController>(static x => x.EditingMultiVisibility),
                    CreateOptionsSection()
                        .BindVisibility<BlueprintController>(static x => x.EditingOptionsVisibility)
                )
            ),
            width: UIColumnWidth.Wide
        ) with
        {
            CloseOnBackdrop = false
        };

    private static StackPanelComponent CreateOptionsSection()
        => UILayout.Stack(10,
            UIText.Subtitle("chatai.blueprint.options.title").SetMargin(UIThickness.All(0, 4, 0, 0)),
            new TextInputComponent(BlueprintController.OptionSearchId)
                .SetSearch()
                .SetDebounceMilliseconds(200)
                .AddTrailingAction(UIIconButtons.New()
                    .SetTooltip("chatai.blueprint.option.add")
                    .OnClick(nameof(BlueprintController.OpenNewOptionDialogAsync))
                ),
            new TableComponent("chatai-blueprint-options")
                .SetVerticalScroll(UIScrollMode.Disabled)
                .SetRowHoverable(true)
                .SetDraggable(true)
                .SetDragHandle(true)
                .SetDragHandlePlacement(UIDragHandlePlacement.Start)
                .BindItems<BlueprintController>(static x => x.EditingOptions)
                .FilterBy<BlueprintOptionRow>(BlueprintController.OptionSearchId, IInputComponent.ValueProperty, static x => x.SearchText)
                .ConfigureDefaultEmptyTemplate(static empty => empty.SetTitle("chatai.blueprint.options.none").Muted().SetTitleWrap(true))
                .AddColumn(
                    "chatai.blueprint.option.label",
                    UIText.Body()
                        .SetTitleWrap(false)
                        .BindTitle<BlueprintOptionRow>(static x => x.Header, UIBindingScope.Relative)
                        .AsContent(TextComponent.TitleProperty),
                    width: UIGridUnit.Star(1)
                )
                .AddColumn(
                    "chatai.blueprint.option.id",
                    UIText.Caption()
                        .Muted()
                        .SetTitleWrap(false)
                        .BindTitle<BlueprintOptionRow>(static x => x.OptionId, UIBindingScope.Relative)
                        .AsContent(TextComponent.TitleProperty)
                )
                .AddColumn(
                    "chatai.blueprint.column.details",
                    UIText.Caption()
                        .Muted()
                        .SetTitleWrap(false)
                        .BindTitle<BlueprintOptionRow>(static x => x.Summary, UIBindingScope.Relative)
                        .AsContent(TextComponent.TitleProperty),
                    width: UIGridUnit.Star(2)
                )
                .AddColumn(
                    UIPhrase.Text(string.Empty),
                    UIIconButtons.Delete()
                        .SetSize(UISize.Small)
                        .SetHorizontalAlignment(UIAlignment.End)
                        .OnClick(nameof(BlueprintController.RemoveEditingOptionAsync), UIAction.ArgCurrentItemKey("optionId")),
                    alignment: UITextAlignment.End
                )
                .OnItemClick(nameof(BlueprintController.EditOption), UIAction.ArgCurrentItemKey("optionId"))
                .OnItemMoveWithItemKey(nameof(BlueprintController.MoveEditingOptionAsync), "optionId", "index")
        );

    private static UIDialog CreateOptionDialog()
        => UIDialogs.Fill(
            BlueprintController.OptionDialogKey,
            "chatai.blueprint.option.item",
            CardEditor.DialogShell(
                UILayout.Stack(12,
                    UIForm.Row(
                        new TextInputComponent()
                            .SetTitle("chatai.blueprint.option.label")
                            .BindValue<BlueprintController>(static x => x.EditingOptionLabel)
                            .OnChange(nameof(BlueprintController.SaveEditingOptionAsync)),
                        new TextInputComponent()
                            .SetTitle("chatai.blueprint.option.id")
                            .SetPlaceholder("chatai.blueprint.option.id.placeholder")
                            .BindValue<BlueprintController>(static x => x.EditingOptionCode)
                            .OnChange(nameof(BlueprintController.SaveEditingOptionAsync))
                    ),
                    UIForm.Row(
                        new TextInputComponent()
                            .SetTitle("chatai.blueprint.option.when")
                            .SetPlaceholder("chatai.blueprint.when.placeholder")
                            .BindValue<BlueprintController>(static x => x.EditingOptionWhen)
                            .OnChange(nameof(BlueprintController.SaveEditingOptionAsync)),
                        new TextInputComponent()
                            .SetTitle("chatai.blueprint.option.default")
                            .SetPlaceholder("chatai.blueprint.option.default.placeholder")
                            .BindValue<BlueprintController>(static x => x.EditingOptionDefault)
                            .OnChange(nameof(BlueprintController.SaveEditingOptionAsync))
                    ),
                    SettingsEditors.MacroInput("chatai.blueprint.option.text", 5, expandable: true)
                        .BindValue<BlueprintController>(static x => x.EditingOptionText)
                        .OnChange(nameof(BlueprintController.SaveEditingOptionAsync)),
                    UILayout.Ends(
                        UIText.Caption("chatai.blueprint.option.parts").Muted().SetVerticalAlignment(UIAlignment.Center),
                        UIButtons.Ghost("chatai.blueprint.option.part.add", UIStandardAction.Add.Icon)
                            .SetSize(UISize.Small)
                            .OnClick(nameof(BlueprintController.AddEditingOptionPart))
                    ),
                    new ItemsViewComponent()
                        .SetVerticalScroll(UIScrollMode.Disabled)
                        .SetSpacing(10)
                        .SetShowEmptyTemplate(false)
                        .BindItems<BlueprintController>(static x => x.EditingOptionParts)
                        .SetTemplate(SettingsEditors.MacroInput(null, 5, expandable: true)
                            .Editable<BlueprintOptionPartRow>(static x => x.PartKey, UIBindingScope.Relative, nameof(BlueprintController.SaveEditingOptionAsync))
                            .AsContent(CodeInputComponent.TitleProperty)
                            .SetHeaderAction(UIIconButtons.Delete()
                                .SetSize(UISize.Small)
                                .OnClick(nameof(BlueprintController.RemoveEditingOptionPartAsync), UIAction.ArgCurrentItemKey("partId"))
                            )
                            .BindValue<BlueprintOptionPartRow>(static x => x.Text, UIBindingScope.Relative)
                            .OnChange(nameof(BlueprintController.SaveEditingOptionAsync))
                        )
                ),
                new ContainerComponent()
                    .AddChild(UIButtons.Primary(UIStandardAction.Done)
                        .OnClick(nameof(BlueprintController.CloseOptionDialogAsync))
                        .SetHorizontalAlignment(UIAlignment.End)
                        .SetPlacement(1, 1, 24, 1)
                    )
            ),
            width: UIColumnWidth.Wide
        ) with
        {
            CloseOnBackdrop = false
        };

    private static UIDialog CreateMarkdownDialog()
        => UIDialogs.Fill(
            BlueprintController.MarkdownDialogKey,
            "chatai.blueprint.markdown.title",
            new ContainerComponent()
                .SetHeight(UILayoutLength.Fill())
                .SetRow(1, UIGridUnit.Star())
                .AddRow(UIGridUnit.Auto())
                .AddChild(SettingsEditors.MacroInput("chatai.blueprint.markdown.field", 20, lineNumbers: true)
                    .SetHeight(UILayoutLength.Fill())
                    .SetVerticalAlignment(UIAlignment.Stretch)
                    .BindValue<BlueprintController>(static x => x.MarkdownDraft)
                    .SetPlacement(1, 1, 24, 1)
                )
                .AddChild(UILayout.Ends(
                        UIText.Note("chatai.blueprint.markdown.hint"),
                        UIButtons.Primary("chatai.blueprint.markdown.apply")
                            .OnClickShowingLoading(nameof(BlueprintController.ApplyMarkdownAsync))
                    )
                    .SetMargin(UIThickness.All(0, 10, 0, 0))
                    .SetPlacement(1, 2, 24, 1)
                ),
            width: UIColumnWidth.Wide
        ) with
        {
            CloseOnBackdrop = false
        };
}
