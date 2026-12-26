using System.Globalization;
using Line.Framework.Default.UIWidgets;
using Line.Framework.Resource;

namespace Example;

/// <summary>
/// 用来输入 <c>ScopeView.ResolutionScale</c> 的输入框：
/// 失去焦点时尝试把文本格式化成数字再应用（解析失败就什么都不做，保留之前的设置）。
/// </summary>
public sealed class ScaleInput : UIInput
{
    private readonly Action<float> apply;

    public ScaleInput(ResourceManager manager, Action<float> apply)
        : base(manager)
    {
        this.apply = apply ?? throw new ArgumentNullException(nameof(apply));
    }

    /// <inheritdoc/>
    public override void WhenFocusLost()
    {
        bool wasFocused = Focused;
        base.WhenFocusLost();
        if (!wasFocused)
            return;

        string text = (Text ?? string.Empty).Trim();
        if (
            float.TryParse(
                text,
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out float value
            )
        )
            apply(value);
    }
}
