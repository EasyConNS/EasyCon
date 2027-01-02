using EasyCon.Core.Config;
using EasyCon.SDLInput;

namespace EasyCon2.Avalonia.Services;

/// <summary>UI 侧按键映射缓存单例：磁盘读写留在配置层，SDLInput 仅依赖 Schema。</summary>
public static class KeyMappingConfigStore
{
    public static KeyMappingStore Instance { get; } = new(
        () => SdlKeyMappingDefaults.ResolveEffective(ConfigManager.LoadKeyMapping()),
        ConfigManager.SaveKeyMapping);
}