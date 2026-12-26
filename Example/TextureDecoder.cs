using Line.Framework.Graphics;
using StbImageSharp;

namespace Example;

/// <summary>
/// 极简贴图解码器：把 PNG/JPG 流解码成 RGBA8 并上传成框架的 <see cref="ITexture"/>（Sampled）。
/// <para>
/// 框架本身不做图片解码（SimpleGame 的贴图也是用 StbImageSharp 解的）——
/// 这里就是「材质 / 贴图解码」最小实现；之后要做材质文件解析（比如 OBJ 的 MTL）也可以接在这之上。
/// </para>
/// </summary>
public static class TextureDecoder
{
    /// <summary>把图片流解码并上传成 GPU 纹理。必须在设备线程（渲染线程）上调用。</summary>
    public static ITexture DecodeToTexture(IGraphicsDevice device, Stream stream)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(stream);

        ImageResult image = ImageResult.FromStream(stream, ColorComponents.RedGreenBlueAlpha);

        var texture = device.ResourceFactory.CreateTexture(
            new TextureCreateInfo
            {
                Width = (uint)image.Width,
                Height = (uint)image.Height,
                Format = PixelFormat.R8G8B8A8UNorm,
                Usage = TextureUsage.Sampled,
                MipLevels = 1,
                ArrayLayers = 1,
            }
        );
        texture.Update(image.Data);
        return texture;
    }
}
