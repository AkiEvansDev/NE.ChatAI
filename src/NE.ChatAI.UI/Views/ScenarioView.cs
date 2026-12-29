using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using NE.ChatAI.Controllers;
using NE.ChatAI.Scenarios;

namespace NE.ChatAI.Views;

internal sealed class ScenarioView : ShellView, IUIViewDefinition
{
    private const double TriggerDialogMinHeight = 400;

    private static readonly OptionItem[] TriggerKinds =
    [
        new() { Id = nameof(ScenarioTriggerKind.Manual), Title = "chatai.scenarios.trigger.manual" },
        new() { Id = nameof(ScenarioTriggerKind.BeforeSend), Title = "chatai.scenarios.trigger.before-send" },
        new() { Id = nameof(ScenarioTriggerKind.BeforeReply), Title = "chatai.scenarios.trigger.before-reply" },
        new() { Id = nameof(ScenarioTriggerKind.AfterReply), Title = "chatai.scenarios.trigger.after-reply" }
    ];

    public static string ViewKey => "chatai.scenarios";

    protected override string PageTitle => "chatai.nav.scenarios";

    protected override bool FillsHeight => true;

    protected override UIColumnWidth? HeadColumnWidth => null;

    protected override IVisualComponent? CreateHeaderTitle()
        => CreateScenarioSelect();

    protected override IVisualComponent[] HeaderActions
        =>
        [
            UIButtons.Icon(AppIcons.Outline(AppIcons.Generation), "chatai.scenarios.panel")
                .InteractOn(EventNames.Click, new OpenDialogEffect(ScenarioController.TriggerDialogKey))
                .BindVisibility<ScenarioController>(static x => x.TriggerVisibility)
        ];

    protected override UIResponsive<UIThickness> ContentPadding
        => UIResponsive<UIThickness>.Create(UIThickness.All(12, 4, 12, 12), md: UIThickness.All(24, 8, 24, 16));

    private static SelectComponent CreateScenarioSelect()
        => new SelectComponent(ScenarioController.SelectId)
            .SetAccessibleName("chatai.scenarios.scenario")
            .SetPlaceholder("chatai.scenarios.scenario")
            .SetGroupTemplate(new DefaultGroupTemplate())
            .SetWidth(UIResponsive<UILayoutLength>.Create(UILayoutLength.Absolute(220), md: UILayoutLength.Absolute(280), xl: UILayoutLength.Absolute(320)))
            .SetMinWidth(UILayoutLength.Absolute(0))
            .SetVerticalAlignment(UIAlignment.Center)
            .BindOptions<ScenarioController>(static x => x.ScenarioOptions)
            .BindValue<ScenarioController>(static x => x.ScenarioId)
            .OnChange(nameof(ScenarioController.SelectScenarioAsync))
            .AddTrailingAction(UIIconButtons.New().OnClick(nameof(ScenarioController.CreateScenarioAsync), UIAction.Arg("copy", false)))
            .AddTrailingAction(UIIconButtons.More()
                .BindItems<ScenarioController>(static x => x.ScenarioActions)
                .OnItemClick(nameof(ScenarioController.ScenarioMenuActionAsync), UIAction.ArgCurrentItemKey("action"))
                .BindVisibility<ScenarioController>(static x => x.EditorVisibility)
            );

    protected override IVisualComponent CreatePage()
        => new ContainerComponent(ScenarioController.PageId)
            .SetRow(1, UIGridUnit.Star())
            .SetHeight(UILayoutLength.Fill())
            .SetWidth(UILayoutLength.Fill())
            .AddChild(new NodesComponent(ScenarioController.CanvasId)
                .BindCatalog<ScenarioController>(static x => x.Catalog)
                .BindPinChoices<ScenarioController>(static x => x.PinChoices)
                .SetAutoSave(true)
                .SetShowRunPanel(true)
                .SetShowRunProgress(true)
                .SetShowMinimap(true)
                .SetNodeActionBar()
                .SetHeight(UILayoutLength.Fill())
                .SetWidth(UILayoutLength.Fill())
                .BindValue<ScenarioController>(static x => x.Sheet, mode: UIBindingMode.OnSubmit)
                .OnSave(nameof(ScenarioController.SaveSheetAsync), UIGraphArguments.Reason("reason"))
                .OnRun(nameof(ScenarioController.SaveSheetAsync))
                .OnStop(nameof(ScenarioController.StopRunAsync))
                .BindVisibility<ScenarioController>(static x => x.EditorVisibility)
                .SetPlacement(1, 1, 24, 1)
            )
            .AddChild(UIPage.Empty(AppIcons.Outline(AppIcons.Scenarios), "chatai.scenarios.none")
                .BindVisibility<ScenarioController>(static x => x.EmptyVisibility)
                .SetPlacement(1, 1, 24, 1)
            );

    protected override IReadOnlyList<UIDialog> CreatePageDialogs()
        =>
        [
            UIDialogs.BoundCreate<ScenarioController>(
                ScenarioController.TriggerDialogKey,
                static x => x.SheetTitle,
                CreateTriggerSettings(),
                icon: AppIcons.Outline(AppIcons.Scenarios),
                width: UIColumnWidth.Reading
            ),
            UIDialogs.BoundForm<ScenarioController>(
                ScenarioController.RenameDialogKey,
                static x => x.RenameDialogTitle,
                null,
                new TextInputComponent()
                    .SetTitle("chatai.settings.name")
                    .BindValue<ScenarioController>(static x => x.RenameName, mode: UIBindingMode.OnSubmit),
                UIButtons.Primary("chatai.settings.rename")
                    .BindTitle<ScenarioController>(static x => x.RenameDialogAction)
                    .OnClick(nameof(ScenarioController.RenameAsync))
            ),
            UIDialogs.BoundConfirm<ScenarioController>(ScenarioController.DeleteDialogKey, "chatai.scenarios.delete.title", static x => x.DeleteQuestion, UIStandardAction.Delete.Title, nameof(ScenarioController.DeleteAsync))
        ];

    private static StackPanelComponent CreateTriggerSettings()
    {
        SelectComponent triggerSelect = new SelectComponent()
            .SetTitle("chatai.scenarios.trigger")
            .SetOptions(TriggerKinds)
            .BindValue<ScenarioController>(static x => x.TriggerKind)
            .OnChange(nameof(ScenarioController.SaveMetaAsync));

        SwitchComponent gateSwitch = new SwitchComponent()
            .SetTitle("chatai.scenarios.gate")
            .BindValue<ScenarioController>(static x => x.GateEnabled)
            .OnChange(nameof(ScenarioController.SaveMetaAsync));

        return UILayout.Stack(12,
                new SwitchComponent()
                    .SetTitle("chatai.scenarios.enabled")
                    .BindValue<ScenarioController>(static x => x.ScenarioEnabled)
                    .OnChange(nameof(ScenarioController.SaveMetaAsync)),
                new SwitchComponent()
                    .SetTitle("chatai.scenarios.pinned")
                    .BindValue<ScenarioController>(static x => x.ScenarioPinned)
                    .OnChange(nameof(ScenarioController.SaveMetaAsync)),
                UIForm.Row(
                    triggerSelect,
                    Number("chatai.scenarios.order", static x => x.ScenarioOrder, ScenarioController.MinOrder, ScenarioController.MaxOrder, 10)
                ),
                UILayout.Stack(10,
                        gateSwitch,
                        UILayout.Stack(10,
                                Number("chatai.scenarios.gate.chance", static x => x.GateChance, 1, ScenarioGate.DefaultChance, 5),
                                Number("chatai.scenarios.gate.cooldown", static x => x.GateCooldown, 0, ScenarioGate.MaxTurns, 1),
                                Number("chatai.scenarios.gate.min-turns", static x => x.GateMinTurns, 0, ScenarioGate.MaxTurns, 1)
                            )
                            .ShownWhen(gateSwitch)
                    )
                    .HiddenWhen(triggerSelect, nameof(ScenarioTriggerKind.Manual))
            )
            .SetMinHeight(UILayoutLength.Absolute(TriggerDialogMinHeight));
    }

    private static NumberInputComponent Number(string title, Expression<Func<ScenarioController, object?>> value, decimal min, decimal max, decimal step)
        => new NumberInputComponent()
            .SetTitle(title)
            .SetShowStepper(true)
            .SetMin(min)
            .SetMax(max)
            .SetStep(step)
            .BindValue(value)
            .OnChange(nameof(ScenarioController.SaveMetaAsync));
}
