using Line.Framework.DepthScope.Input;
using Line.Framework.DepthScope.Objects;
using Line.Framework.IO;
using Line.Framework.IO.Events;

namespace Line.Framework.DepthScope.Input;

/// <summary>
/// 把 Scope 上的键盘 / 文本输入转发进 <see cref="ScopeScreen"/> 的内部 2D UI：
/// 继承了 <see cref="ScopeKeyboardHandler"/> 的焦点链门控（Screen 在 Scope 焦点链上才收），
/// 收到后合成 <see cref="KeyboardEvent"/> / <see cref="TextInputEvent"/> 派发给内部 UI 的 UIManager。
/// </summary>
public sealed class ScopeScreenKeyboardHandler : ScopeKeyboardHandler
{
    private readonly ScopeScreen screen;

    public ScopeScreenKeyboardHandler(ScopeInputManager manager, ScopeScreen screen)
        : base(manager)
    {
        this.screen = screen ?? throw new ArgumentNullException(nameof(screen));

        KeyDown += key => Dispatch(new KeyboardEvent(null, TimeSpan.Zero, key, true, false, default));
        KeyUp += key => Dispatch(new KeyboardEvent(null, TimeSpan.Zero, key, false, false, default));
        TextInput += text => Dispatch(new TextInputEvent(null, TimeSpan.Zero, text));
    }

    private void Dispatch(IWindowEvent evt) => screen.Root?.Input?.UIManager?.Dispatch(evt);
}
