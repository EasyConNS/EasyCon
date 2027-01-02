namespace EasyDevice;

public sealed class ECKey(string name, int keyCode, Action<SwitchReport> down, Action<SwitchReport> up)
{
    public readonly string Name = name;
    public readonly int KeyCode = keyCode;
    public readonly Action<SwitchReport> Down = down;
    public readonly Action<SwitchReport> Up = up;
}


[Flags]
public enum DirectionKey
{
    None = 0x0,
    Up = 0x1,
    Down = 0x2,
    Left = 0x4,
    Right = 0x8,
}