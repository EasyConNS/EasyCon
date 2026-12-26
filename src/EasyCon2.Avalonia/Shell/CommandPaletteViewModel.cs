using CommunityToolkit.Mvvm.ComponentModel;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows.Input;

namespace EasyCon2.Avalonia.Shell;

/// <summary>解析命令面板中「命令 参数」的动态参数；返回 false 表示参数无效。</summary>
public delegate bool CommandPaletteArgumentResolver(string argument, out object? parameter);

/// <summary>命令面板的一项：稳定键、标题、分类、快捷键与要执行的命令。</summary>
public sealed record CommandPaletteItem(string Key, string Title, string Category, string Shortcut, ICommand? Command, object? Parameter = null)
{
    /// <summary>额外搜索别名（例如中英文参数词），参与模糊匹配。</summary>
    public string Keywords { get; init; } = string.Empty;

    /// <summary>动态参数说明，例如「参数：浅色 / 暖色 / 深色」。</summary>
    public string ArgumentHint { get; init; } = string.Empty;

    /// <summary>非空表示该项接受「命令 参数」形式的动态参数。</summary>
    public CommandPaletteArgumentResolver? ArgumentResolver { get; init; }

    /// <summary>需要参数但当前查询尚未提供有效参数。</summary>
    public bool NeedsArgument => ArgumentResolver != null && Parameter == null;

    /// <summary>列表行内显示的参数提示；参数已解析时隐藏。</summary>
    public string ActiveArgumentHint => NeedsArgument ? ArgumentHint : string.Empty;
}

/// <summary>
/// 命令面板状态机：打开时提供命令清单，支持模糊过滤与最近使用排序，上下键移动，回车执行，Esc 关闭。
/// 只持有命令引用和字符串，不接触任何 Avalonia 控件类型（键盘输入由 View 的 code-behind 转发）。
/// </summary>
public partial class CommandPaletteViewModel : ObservableObject
{
    private readonly List<CommandPaletteItem> _allItems = [];
    private readonly List<string> _recentKeys = [];
    private Action<string>? _onExecuted;

    public ObservableCollection<CommandPaletteItem> FilteredCommands { get; } = [];

    [ObservableProperty]
    private bool _isOpen;

    [ObservableProperty]
    private string _query = string.Empty;

    [ObservableProperty]
    private int _selectedIndex = -1;

    public bool HasNoMatches => FilteredCommands.Count == 0;

    /// <summary>
    /// 打开命令面板。最近执行的命令会排在空查询列表前部，并在模糊匹配时获得加分；
    /// 执行命令后通过 <paramref name="onExecuted"/> 回传稳定键，由外层负责持久化。
    /// </summary>
    public void Open(IEnumerable<CommandPaletteItem> items, IEnumerable<string>? recentKeys = null, Action<string>? onExecuted = null)
    {
        _allItems.Clear();
        _allItems.AddRange(items);
        _recentKeys.Clear();
        if (recentKeys != null)
            _recentKeys.AddRange(recentKeys);
        _onExecuted = onExecuted;
        Query = string.Empty;
        ApplyFilter();
        IsOpen = true;
    }

    public void Close()
    {
        IsOpen = false;
    }

    partial void OnQueryChanged(string value) => ApplyFilter();

    partial void OnIsOpenChanged(bool value)
    {
        if (value)
            return;

        _allItems.Clear();
        _recentKeys.Clear();
        _onExecuted = null;
        FilteredCommands.Clear();
        Query = string.Empty;
        SelectedIndex = -1;
        OnPropertyChanged(nameof(HasNoMatches));
    }

    public void MoveSelection(int delta)
    {
        if (FilteredCommands.Count == 0)
        {
            SelectedIndex = -1;
            return;
        }

        int current = SelectedIndex < 0 ? 0 : SelectedIndex;
        SelectedIndex = (current + delta % FilteredCommands.Count + FilteredCommands.Count) % FilteredCommands.Count;
    }

    public void ExecuteSelected()
    {
        if (SelectedIndex < 0 || SelectedIndex >= FilteredCommands.Count)
            return;

        CommandPaletteItem item = FilteredCommands[SelectedIndex];
        if (item.NeedsArgument)
            return;
        if (item.Command is not { } command || !command.CanExecute(item.Parameter))
            return;

        Action<string>? onExecuted = _onExecuted;
        Close();
        onExecuted?.Invoke(item.Key);
        command.Execute(item.Parameter);
    }

    private void ApplyFilter()
    {
        string query = Query.Trim();
        List<ScoredItem> matches = [];
        for (int index = 0; index < _allItems.Count; index++)
        {
            CommandPaletteItem item = _allItems[index];
            int recentRank = _recentKeys.IndexOf(item.Key);
            CommandPaletteItem candidate = item;
            int score;
            if (query.Length == 0)
            {
                if (recentRank >= 0)
                    score = 10000 - recentRank;
                else
                    score = 0;
            }
            else
            {
                bool matched;
                if (item.ArgumentResolver != null && TryMatchWithArgument(query, item, out candidate, out score))
                {
                    matched = true;
                }
                else if (TryScore(query, item, out score))
                {
                    candidate = item;
                    matched = true;
                }
                else
                {
                    matched = false;
                }

                if (!matched)
                    continue;
                if (recentRank >= 0)
                    score += 120;
            }

            matches.Add(new ScoredItem(candidate, score, index));
        }

        IEnumerable<ScoredItem> ordered = matches
            .OrderByDescending(match => match.Score)
            .ThenBy(match => match.Index);

        FilteredCommands.Clear();
        foreach (ScoredItem match in ordered)
            FilteredCommands.Add(match.Item);

        SelectedIndex = FilteredCommands.Count > 0 ? 0 : -1;
        OnPropertyChanged(nameof(HasNoMatches));
    }

    /// <summary>把查询末尾词作为参数尝试解析（例如「配色 深色」），前缀按命令文本模糊匹配。</summary>
    private static bool TryMatchWithArgument(string query, CommandPaletteItem item, out CommandPaletteItem matched, out int score)
    {
        matched = item;
        score = 0;
        string[] tokens = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (int split = tokens.Length - 1; split >= 1; split--)
        {
            string argument = string.Join(' ', tokens[split..]);
            if (item.ArgumentResolver == null || !item.ArgumentResolver(argument, out object? parameter) || parameter == null)
                continue;

            string commandText = string.Join(' ', tokens[..split]);
            if (!TryScore(commandText, item, out int prefixScore))
                continue;

            matched = item with { Parameter = parameter };
            score = prefixScore + 80;
            return true;
        }

        return false;
    }

    private static bool TryScore(string query, CommandPaletteItem item, out int score)
    {
        score = 0;
        string haystack = $"{item.Title} {item.Category} {item.Shortcut} {item.Keywords}";
        string[] tokens = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (string token in tokens)
        {
            if (!TryFuzzyToken(token, haystack, out int tokenScore))
                return false;
            score += tokenScore;
        }

        if (item.Title.Contains(query, StringComparison.OrdinalIgnoreCase))
            score += 500;
        else if (item.Category.Contains(query, StringComparison.OrdinalIgnoreCase))
            score += 180;
        else if (item.Shortcut.Contains(query, StringComparison.OrdinalIgnoreCase))
            score += 160;

        return true;
    }

    private static bool TryFuzzyToken(string token, string haystack, out int score)
    {
        score = 0;
        int hayIndex = 0;
        int firstIndex = -1;
        int previousIndex = -2;
        int contiguous = 0;

        foreach (char queryChar in token)
        {
            while (hayIndex < haystack.Length
                   && char.ToUpperInvariant(haystack[hayIndex]) != char.ToUpperInvariant(queryChar))
            {
                hayIndex++;
            }

            if (hayIndex >= haystack.Length)
                return false;

            if (firstIndex < 0)
                firstIndex = hayIndex;
            if (hayIndex == previousIndex + 1)
                contiguous++;

            previousIndex = hayIndex;
            hayIndex++;
        }

        score = 60 - Math.Min(firstIndex, 20) + contiguous * 8 + token.Length * 2;
        return true;
    }

    private readonly record struct ScoredItem(CommandPaletteItem Item, int Score, int Index);
}