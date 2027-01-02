namespace EasyDevice;

internal class KeyStroke(ECKey key, bool up = false, int duration = 0, DateTime time = default)
{
    public readonly ECKey Key = key;
    public int KeyCode => Key.KeyCode;
    public readonly bool Up = up;
    public readonly int Duration = duration;
    public readonly DateTime Time = time == default ? DateTime.Now : time;
}