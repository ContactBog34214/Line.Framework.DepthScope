using System.Numerics;
using Line.Framework.DepthScope.Input;
using Line.Framework.DepthScope.Objects;
using Line.Framework.IO;
using Line.Framework.IO.Events;

namespace Line.Framework.DepthScope.Input;

/// <summary>
/// <see cref="ScopeScreen"/> 内部 UI 子树用的输入根：除了 <see cref="CursorPosition"/> 之外
/// 全部转发给真实输入根（<c>InputModule.Legacy</c> 之类）。
/// <para>
/// <b>为什么需要它</b>：内部 UI 的控件（例如 <c>UIInput</c> 的滚轮滚动）会用
/// <see cref="IInputRoot.CursorPosition"/> 判断“指针在不在自己身上”，而那是<b>屏幕 UI 空间</b>
/// 的坐标；内部 UI 在自己的离屏像素空间里布局（与屏幕 UI 空间差一个 3D 投影换算），
/// 直接拿全局光标位置永远命中不了。这里把 <see cref="CursorPosition"/> 换成
/// 「指针在屏上的位置 × 离屏分辨率」，其余（键盘状态、剪贴板、事件流）照旧走真实输入根。
/// </para>
/// </summary>
public sealed class ScopeScreenInputRoot : IInputRoot
{
    private readonly ScopeScreen screen;
    private readonly IInputRoot inner;

    public ScopeScreenInputRoot(ScopeScreen screen, IInputRoot inner)
    {
        this.screen = screen ?? throw new ArgumentNullException(nameof(screen));
        this.inner = inner ?? throw new ArgumentNullException(nameof(inner));
    }

    /// <summary>指针在内部 UI 空间里的位置（指针不在屏上时给一个远在界外的点）。</summary>
    public Vector2 CursorPosition =>
        screen.PointerInside
            ? screen.PointerUV * screen.LastResolution
            : new Vector2(-1e6f, -1e6f);

    public IMouse Mouse => inner.Mouse;
    public IKey Keyboard => inner.Keyboard;
    public ITouchDevice Touch => inner.Touch;
    public bool IsPointerTouch => inner.IsPointerTouch;
    public float Scale => inner.Scale;
    public bool IsTouchActive => inner.IsTouchActive;
    public bool IsKeyDown(KeyCode key) => inner.IsKeyDown(key);
    public bool IsMouseButtonDown(MouseButton button) => inner.IsMouseButtonDown(button);
    public string GetClipBoardText() => inner.GetClipBoardText();
    public bool SetClipBoardText(string text) => inner.SetClipBoardText(text);

    public event Action<IWindowEvent> RawEvent
    {
        add => inner.RawEvent += value;
        remove => inner.RawEvent -= value;
    }

    public event Action<KeyCode> KeyDown
    {
        add => inner.KeyDown += value;
        remove => inner.KeyDown -= value;
    }

    public event Action<KeyCode> KeyUp
    {
        add => inner.KeyUp += value;
        remove => inner.KeyUp -= value;
    }

    public event Action<string> TextInput
    {
        add => inner.TextInput += value;
        remove => inner.TextInput -= value;
    }

    public event Action<IMouse, MouseButton> MouseDown
    {
        add => inner.MouseDown += value;
        remove => inner.MouseDown -= value;
    }

    public event Action<IMouse, MouseButton> MouseUp
    {
        add => inner.MouseUp += value;
        remove => inner.MouseUp -= value;
    }

    public event Action<IMouse> MouseWheel
    {
        add => inner.MouseWheel += value;
        remove => inner.MouseWheel -= value;
    }

    public event Action<IMouse> MouseMove
    {
        add => inner.MouseMove += value;
        remove => inner.MouseMove -= value;
    }

    public event Action<(ulong Id, ICursor Finger)> FingerDown
    {
        add => inner.FingerDown += value;
        remove => inner.FingerDown -= value;
    }

    public event Action<(ulong Id, ICursor Finger)> FingerUp
    {
        add => inner.FingerUp += value;
        remove => inner.FingerUp -= value;
    }

    public event Action<(ulong Id, ICursor Finger)> FingerMove
    {
        add => inner.FingerMove += value;
        remove => inner.FingerMove -= value;
    }

    public event Action<ICursor> CursorDown
    {
        add => inner.CursorDown += value;
        remove => inner.CursorDown -= value;
    }

    public event Action<ICursor> CursorMove
    {
        add => inner.CursorMove += value;
        remove => inner.CursorMove -= value;
    }

    public event Action<ICursor> CursorUp
    {
        add => inner.CursorUp += value;
        remove => inner.CursorUp -= value;
    }
}
