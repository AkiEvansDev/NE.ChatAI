using NE.ChatAI.Controllers;

namespace NE.ChatAI.Views;

internal sealed class SchemaView : ShellView, IUIViewDefinition
{
    public static string ViewKey => "chatai.schema";

    protected override string PageTitle => "chatai.nav.schema";

    protected override bool FillsHeight => true;

    protected override UIColumnWidth? HeadColumnWidth => null;

    protected override UIResponsive<UIThickness> ContentPadding
        => UIResponsive<UIThickness>.Create(UIThickness.All(12, 4, 12, 12), md: UIThickness.All(24, 8, 24, 16));

    protected override IVisualComponent CreatePage()
        => new ContainerComponent(SchemaController.PageId)
            .SetRow(1, UIGridUnit.Star())
            .SetHeight(UILayoutLength.Fill())
            .SetWidth(UILayoutLength.Fill())
            .AddChild(new LayeredGraphComponent(SchemaController.CanvasId)
                .SetDirection(UIGraphDirection.LeftToRight)
                .SetNodeShape(UIGraphNodeShape.Card)
                .SetEditStructure(false)
                .SetShowMenuPanel(true)
                .RemoveMenuEntries(UIGraphCommands.Save)
                .SetShowMinimap(true)
                .SetHeight(UILayoutLength.Fill())
                .SetWidth(UILayoutLength.Fill())
                .BindItems<SchemaController>(static x => x.Nodes)
                .BindValue<SchemaController>(static x => x.GraphDocument, mode: UIBindingMode.OneWay)
                .OnNodeClick(nameof(SchemaController.OpenNodeAsync), "nodeId")
                .BindVisibility<SchemaController>(static x => x.GraphVisibility)
                .SetPlacement(1, 1, 24, 1)
            )
            .AddChild(UIPage.Empty(AppIcons.Outline(AppIcons.Schema), "chatai.schema.empty", "chatai.schema.empty.hint")
                .BindVisibility<SchemaController>(static x => x.EmptyVisibility)
                .SetPlacement(1, 1, 24, 1)
            );
}
