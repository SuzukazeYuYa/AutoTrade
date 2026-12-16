using System;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;

namespace AutoTrade;

/// <summary>
/// 插件图标。图片以嵌入资源形式打进 dll（Assets/icon.png → AutoTrade.Assets.icon.png），
/// 用 ITextureProvider 加载，避免依赖 dll 同目录下是否还有图片文件。
/// </summary>
internal static class IconTexture
{
    private const string ResourceName = "AutoTrade.Assets.icon.png";

    private static ISharedImmediateTexture? _texture;
    private static bool _loadTried;

    /// <summary>拿到可绘制的纹理；还没解码好或加载失败时返回 null，调用方跳过绘制即可。</summary>
    internal static IDalamudTextureWrap? Wrap
    {
        get
        {
            if (!_loadTried)
            {
                _loadTried = true;
                try
                {
                    _texture = Svc.Texture.GetFromManifestResource(typeof(IconTexture).Assembly, ResourceName);
                }
                catch (Exception ex)
                {
                    Svc.Log.Warning(ex, "[AutoTrade] 图标加载失败，界面将不显示图标");
                }
            }

            return _texture?.GetWrapOrDefault();
        }
    }
}
