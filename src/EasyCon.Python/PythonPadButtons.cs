#nullable enable

using EasyScript;

namespace EasyCon.Python;

/// <summary>
/// Python <c>easycon.pad</c> 的按键常量：每个常量独占一个二进制位，多个按键用 <c>+</c> 相加组合。
/// </summary>
internal static class PythonPadButtons
{
    private readonly record struct Entry(GamePadKey Key, string Name, int Value, bool IsDirection, bool IsStick);

    private static readonly Entry[] Entries =
    {
        new(GamePadKey.A, "A", 1 << 0, false, false),
        new(GamePadKey.B, "B", 1 << 1, false, false),
        new(GamePadKey.X, "X", 1 << 2, false, false),
        new(GamePadKey.Y, "Y", 1 << 3, false, false),
        new(GamePadKey.L, "L", 1 << 4, false, false),
        new(GamePadKey.R, "R", 1 << 5, false, false),
        new(GamePadKey.ZL, "ZL", 1 << 6, false, false),
        new(GamePadKey.ZR, "ZR", 1 << 7, false, false),
        new(GamePadKey.MINUS, "MINUS", 1 << 8, false, false),
        new(GamePadKey.PLUS, "PLUS", 1 << 9, false, false),
        new(GamePadKey.LCLICK, "LCLICK", 1 << 10, false, false),
        new(GamePadKey.RCLICK, "RCLICK", 1 << 11, false, false),
        new(GamePadKey.HOME, "HOME", 1 << 12, false, false),
        new(GamePadKey.CAPTURE, "CAPTURE", 1 << 13, false, false),
        new(GamePadKey.TOP, "TOP", 1 << 14, true, false),
        new(GamePadKey.TOP_RIGHT, "TOP_RIGHT", 1 << 15, true, false),
        new(GamePadKey.RIGHT, "RIGHT", 1 << 16, true, false),
        new(GamePadKey.DOWN_RIGHT, "DOWN_RIGHT", 1 << 17, true, false),
        new(GamePadKey.DOWN, "DOWN", 1 << 18, true, false),
        new(GamePadKey.DOWN_LEFT, "DOWN_LEFT", 1 << 19, true, false),
        new(GamePadKey.LEFT, "LEFT", 1 << 20, true, false),
        new(GamePadKey.TOP_LEFT, "TOP_LEFT", 1 << 21, true, false),
        new(GamePadKey.LS, "LS", 1 << 22, false, true),
        new(GamePadKey.RS, "RS", 1 << 23, false, true),
    };

    public static IReadOnlyList<PythonConstantModel> Constants { get; } = BuildConstants();

    private static PythonConstantModel[] BuildConstants()
        => Entries.Select(e => new PythonConstantModel(e.Name, e.Value)).ToArray();

    public static IReadOnlyList<GamePadKey> DecodeButtons(long mask)
    {
        List<Entry> entries = DecodeEntries(mask);
        if (entries.Any(e => e.IsStick))
        {
            throw new PythonBridgeArgumentException("按键参数不接受 LS/RS，请使用 click_stick / set_stick");
        }

        if (entries.Count(e => e.IsDirection) > 1)
        {
            throw new PythonBridgeArgumentException("方向键一次只能使用一个常量，对角方向请使用 TOP_RIGHT 等预定义常量");
        }

        return entries.Select(e => e.Key).ToList();
    }

    public static GamePadKey DecodeStick(long mask)
    {
        List<Entry> entries = DecodeEntries(mask);
        if (entries.Count != 1 || !entries[0].IsStick)
        {
            throw new PythonBridgeArgumentException("摇杆参数必须是单个 easycon.pad.LS 或 easycon.pad.RS");
        }

        return entries[0].Key;
    }

    public static GamePadKey DecodeSingle(long mask)
    {
        List<Entry> entries = DecodeEntries(mask);
        if (entries.Count != 1)
        {
            throw new PythonBridgeArgumentException("该参数只接受单个 easycon.pad 常量");
        }

        return entries[0].Key;
    }

    private static List<Entry> DecodeEntries(long mask)
    {
        if (mask <= 0)
        {
            throw new PythonBridgeArgumentException(
                $"无效的按键组合：{mask}；请使用 easycon.pad 常量（如 easycon.pad.A），多个按键用 + 相加");
        }

        long remaining = mask;
        var result = new List<Entry>();
        foreach (Entry entry in Entries)
        {
            if ((remaining & entry.Value) != 0)
            {
                result.Add(entry);
                remaining &= ~(long)entry.Value;
            }
        }

        if (remaining != 0)
        {
            throw new PythonBridgeArgumentException(
                $"无效的按键组合：{mask}；只能使用 easycon.pad 预定义常量，多个按键用 + 相加");
        }

        return result;
    }
}