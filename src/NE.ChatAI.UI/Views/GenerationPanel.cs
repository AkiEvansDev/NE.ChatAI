using System;
using System.Linq.Expressions;
using NE.ChatAI.Controllers;
using NE.ChatAI.Samplers;

namespace NE.ChatAI.Views;

internal static class GenerationPanel
{
    public static TextComponent CreateHeading()
        => UIText.Subtitle("chatai.panel.generation")
            .SetDescriptionPlain(true)
            .SetTooltipPlain(true)
            .AsContent(TextComponent.DescriptionProperty, ITooltipComponent.TooltipProperty)
            .BindDescription<ShellController>(static x => x.ModelName)
            .BindTooltip<ShellController>(static x => x.ModelName);

    public static StackPanelComponent Create()
    {
        SwitchComponent contextAuto = CreateContextAuto();
        SelectComponent seedMode = new SelectComponent()
            .SetTitle("chatai.samplers.seed")
            .SetOptions(ShellController.SeedModes)
            .BindValue<ShellController>(static x => x.SeedMode)
            .OnChange(nameof(ShellController.SaveSamplersAsync));

        // Only ChatView mounts this panel, so ChatSeed binds directly to ChatController.
        NumberInputComponent chatSeed = Number<ChatController>("chatai.samplers.chat-seed", static x => x.ChatSeed, 0, int.MaxValue, 1, nameof(ChatController.SaveChatSeedAsync))
            .ShownWhen(seedMode, nameof(SeedMode.PerChat));

        return UILayout.Stack(16,
            UILayout.Stack(12,
                CreateThinking(),
                CreateIncludeNames(),
                contextAuto,
                Number<ShellController>("chatai.generation.context.length", static x => x.ContextValue, 512, 1048576, 1024, nameof(ShellController.SaveContextAsync))
                    .HiddenWhen(contextAuto),
                Number<ShellController>("chatai.samplers.reply-length", static x => x.ReplyLength, 16, 8192, 16, nameof(ShellController.SaveSamplersAsync))
            ),
            Fold("chatai.generation.samplers", true,
                Select("chatai.generation.samplers.preset", static x => x.SamplerOptions, static x => x.SamplersId, nameof(ShellController.SelectPresetsAsync)),
                Slider("chatai.samplers.temperature", static x => x.Temperature, 0, 2, 0.05m),
                Slider("chatai.samplers.min-p", static x => x.MinP, 0, 1, 0.01m)
                    .BindVisibility<ShellController>(static x => x.ExtendedSamplersVisibility),
                Slider("chatai.samplers.top-p", static x => x.TopP, 0, 1, 0.01m),
                Slider("chatai.samplers.repetition-penalty", static x => x.RepetitionPenalty, 1, 2, 0.01m)
                    .BindVisibility<ShellController>(static x => x.ExtendedSamplersVisibility),
                seedMode,
                Number<ShellController>("chatai.samplers.seed-value", static x => x.SeedValue, 0, int.MaxValue, 1, nameof(ShellController.SaveSamplersAsync))
                    .ShownWhen(seedMode, nameof(SeedMode.Fixed)),
                chatSeed
            ),
            Fold("chatai.generation.presets", false,
                Select("chatai.generation.connection", static x => x.ConnectionOptions, static x => x.ConnectionId, nameof(ShellController.SelectConnectionAsync))
                    .AddTrailingAction(UIButtons.Icon(AppIcons.Outline(AppIcons.Connect), "chatai.connection.check").OnClickShowingLoading(nameof(ShellController.CheckConnectionAsync))),
                UIText.Note().BindDescription<ShellController>(static x => x.ModelLine),
                new SearchComponent()
                    .SetTitle("chatai.settings.connection.model")
                    .SetPlaceholder("chatai.settings.connection.model.placeholder")
                    .SetAllowFreeText()
                    .BindOptions<ShellController>(static x => x.ActiveModelOptions)
                    .BindValue<ShellController>(static x => x.ActiveModelId)
                    .BindVisibility<ShellController>(static x => x.ModelSelectorVisibility)
                    .OnChange(nameof(ShellController.SaveActiveModelAsync))
                    .AddTrailingAction(UIIconButtons.Refresh().OnClickShowingLoading(nameof(ShellController.RefreshActiveModelsAsync))),
                Select("chatai.generation.format", static x => x.FormatOptions, static x => x.FormatId, nameof(ShellController.SelectPresetsAsync))
                    .BindVisibility<ShellController>(static x => x.FormatSelectorVisibility),
                Select("chatai.generation.system-prompt", static x => x.SystemPromptOptions, static x => x.SystemPromptId, nameof(ShellController.SelectPresetsAsync)),
                Select("chatai.generation.prompt", static x => x.PromptOptions, static x => x.PromptId, nameof(ShellController.SelectPresetsAsync))
            )
        );
    }

    private static SwitchComponent CreateContextAuto()
        => new SwitchComponent()
            .SetTitle("chatai.generation.context.auto")
            .SetDescription("chatai.generation.context.auto.description")
            .BindValue<ShellController>(static x => x.ContextAuto)
            .OnChange(nameof(ShellController.SaveContextAsync));

    private static SwitchComponent CreateThinking()
        => new SwitchComponent()
            .SetTitle("chatai.generation.thinking")
            .SetDescription("chatai.generation.thinking.description")
            .BindValue<ShellController>(static x => x.Thinking)
            .BindEnabled<ShellController>(static x => x.ThinkingAvailable)
            .OnChange(nameof(ShellController.SaveThinkingAsync));

    private static SwitchComponent CreateIncludeNames()
        => new SwitchComponent()
            .SetTitle("chatai.generation.include-names")
            .SetDescription("chatai.generation.include-names.description")
            .BindValue<ShellController>(static x => x.IncludeNames)
            .OnChange(nameof(ShellController.SaveIncludeNamesAsync));

    private static NumberInputComponent Number<TSource>(string title, Expression<Func<TSource, object?>> value, decimal min, decimal max, decimal step, string command)
        => new NumberInputComponent()
            .SetTitle(title)
            .SetShowStepper(true)
            .SetMin(min)
            .SetMax(max)
            .SetStep(step)
            .BindValue(value)
            .OnChange(command);

    private static ExpanderComponent Fold(string title, bool expanded, params IVisualComponent[] children)
        => UIPage.Fold(title, expanded, UILayout.Stack(12, children));

    private static SelectComponent Select(string title, Expression<Func<ShellController, object?>> options, Expression<Func<ShellController, object?>> value, string command)
        => new SelectComponent()
            .SetTitle(title)
            .SetGroupTemplate(new DefaultGroupTemplate())
            .BindOptions(options)
            .BindValue(value)
            .OnChange(command);

    private static SliderComponent Slider(string title, Expression<Func<ShellController, object?>> value, decimal min, decimal max, decimal step)
        => new SliderComponent()
            .SetTitle(title)
            .SetMin(min)
            .SetMax(max)
            .SetStep(step)
            .SetShowValue(true)
            .BindValue(value)
            .OnChange(nameof(ShellController.SaveSamplersAsync));
}
