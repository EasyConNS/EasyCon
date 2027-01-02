using EasyCon2.Avalonia.Shell;
using System.Windows.Input;

namespace EasyCon2.Avalonia.UiTests;

/// <summary>
/// 命令面板状态机：模糊过滤、最近使用排序与执行回调回归。
/// </summary>
[TestFixture]
public class CommandPaletteViewModelTests
{
    [Test]
    public void Open_WithRecentKeys_PutsRecentCommandsFirstWhenQueryEmpty()
    {
        TestCommand command = new();
        CommandPaletteItem[] items =
        [
            new("run-script", "运行脚本", "运行", "F5", command),
            new("open-script", "打开脚本", "文件", "", command),
            new("format-script", "格式化脚本", "编辑", "Ctrl+Shift+F", command),
        ];

        CommandPaletteViewModel palette = new();
        palette.Open(items, ["format-script", "open-script"]);

        Assert.That(palette.FilteredCommands.Select(item => item.Key),
            Is.EqualTo(new[] { "format-script", "open-script", "run-script" }));
        Assert.That(palette.SelectedIndex, Is.EqualTo(0));
    }

    [Test]
    public void FuzzyQuery_MatchesSubsequenceAndShortcut_AndRanksRecentFirst()
    {
        TestCommand command = new();
        CommandPaletteItem[] items =
        [
            new("open-script", "打开脚本", "文件", "", command),
            new("close-script", "关闭脚本", "文件", "", command),
            new("format-script", "格式化脚本", "编辑", "Ctrl+Shift+F", command),
        ];

        CommandPaletteViewModel palette = new();
        palette.Open(items, ["close-script"]);

        palette.Query = "脚本";
        Assert.That(palette.FilteredCommands.Select(item => item.Key),
            Is.EqualTo(new[] { "close-script", "open-script", "format-script" }),
            "最近使用的命令应在同分时排前");

        palette.Query = "格脚";
        Assert.That(palette.FilteredCommands.Select(item => item.Key),
            Is.EqualTo(new[] { "format-script" }),
            "非连续子序列应能匹配标题");

        palette.Query = "脚本 格";
        Assert.That(palette.FilteredCommands.Select(item => item.Key),
            Is.EqualTo(new[] { "format-script" }),
            "空格应作为多关键词 AND 过滤");

        palette.Query = "Ctrl+Shift+F";
        Assert.That(palette.FilteredCommands.Select(item => item.Key),
            Is.EqualTo(new[] { "format-script" }),
            "快捷键也能被搜索");
    }

    [Test]
    public void ExecuteSelected_ReportsStableKeyAndClosesBeforeExecuting()
    {
        string? reportedKey = null;
        bool paletteOpenWhenCommandRuns = true;
        CommandPaletteViewModel? palette = null;
        TestCommand inspecting = new(() => paletteOpenWhenCommandRuns = palette?.IsOpen == true);
        CommandPaletteItem[] items =
        [
            new("format-script", "格式化脚本", "编辑", "Ctrl+Shift+F", inspecting),
        ];

        palette = new CommandPaletteViewModel();
        palette.Open(items, null, key => reportedKey = key);
        palette.ExecuteSelected();

        Assert.Multiple(() =>
        {
            Assert.That(reportedKey, Is.EqualTo("format-script"));
            Assert.That(inspecting.ExecutionCount, Is.EqualTo(1));
            Assert.That(paletteOpenWhenCommandRuns, Is.False);
            Assert.That(palette.IsOpen, Is.False);
            Assert.That(palette.FilteredCommands, Is.Empty);
        });
    }

    [Test]
    public void DynamicArgument_ResolvesParameterAndExecutes()
    {
        TestCommand command = new();
        CommandPaletteItem item = new("color-scheme", "切换配色方案", "视图", string.Empty, command)
        {
            Keywords = "配色 颜色 浅色 暖色 深色",
            ArgumentHint = "参数：浅色 / 暖色 / 深色",
            ArgumentResolver = (string argument, out object? parameter) =>
            {
                parameter = argument == "深色" ? "深色" : null;
                return parameter != null;
            },
        };
        CommandPaletteViewModel palette = new();
        palette.Open([item]);

        palette.Query = "配色 深色";
        Assert.That(palette.FilteredCommands, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(palette.FilteredCommands[0].Parameter, Is.EqualTo("深色"));
            Assert.That(palette.FilteredCommands[0].NeedsArgument, Is.False);
            Assert.That(palette.FilteredCommands[0].ActiveArgumentHint, Is.Empty);
        });

        palette.ExecuteSelected();
        Assert.Multiple(() =>
        {
            Assert.That(command.ExecutionCount, Is.EqualTo(1));
            Assert.That(command.LastParameter, Is.EqualTo("深色"));
            Assert.That(palette.IsOpen, Is.False);
        });
    }

    [Test]
    public void DynamicArgument_ShowsHintWhenMissing_AndKeepsPaletteOpenOnExecute()
    {
        TestCommand command = new();
        CommandPaletteItem item = new("color-scheme", "切换配色方案", "视图", string.Empty, command)
        {
            Keywords = "配色 颜色 浅色 暖色 深色",
            ArgumentHint = "参数：浅色 / 暖色 / 深色",
            ArgumentResolver = (string argument, out object? parameter) =>
            {
                parameter = argument == "深色" ? "深色" : null;
                return parameter != null;
            },
        };
        CommandPaletteViewModel palette = new();
        palette.Open([item]);

        palette.Query = "配色";
        Assert.That(palette.FilteredCommands, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(palette.FilteredCommands[0].NeedsArgument, Is.True);
            Assert.That(palette.FilteredCommands[0].ActiveArgumentHint, Is.EqualTo("参数：浅色 / 暖色 / 深色"));
        });

        palette.ExecuteSelected();
        Assert.Multiple(() =>
        {
            Assert.That(command.ExecutionCount, Is.EqualTo(0));
            Assert.That(palette.IsOpen, Is.True);
        });

        palette.Query = "配色 荧光";
        Assert.That(palette.FilteredCommands, Is.Empty);
    }

    private sealed class TestCommand : ICommand
    {
        private readonly Action? _onExecute;

        public TestCommand(Action? onExecute = null)
        {
            _onExecute = onExecute;
        }

        public int ExecutionCount { get; private set; }

        public object? LastParameter { get; private set; }

        public event EventHandler? CanExecuteChanged
        {
            add { }
            remove { }
        }

        public bool CanExecute(object? parameter) => true;

        public void Execute(object? parameter)
        {
            ExecutionCount++;
            LastParameter = parameter;
            _onExecute?.Invoke();
        }
    }
}