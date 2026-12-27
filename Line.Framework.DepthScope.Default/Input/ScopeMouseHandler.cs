using Line.Framework.Default.IO.Input;
using Line.Framework.DepthScope.Input;
using Line.Framework.DepthScope.Scene;
using Line.Framework.IO;
using Line.Framework.IO.Events;

namespace Line.Framework.DepthScope.Input;

/// <summary>
/// 3D 对象上的鼠标处理器（对应 UI 的 <c>UIMouseHandler</c>）：
/// 指针射线命中所属对象（且它是最近的命中的对象）才接收，按下的对象拖到界外也继续收 up。
/// <para>
/// 事件里的命中点带 <see cref="ScopeHit"/>（世界 / 本地 / UV）。用法照 UI 按钮：
/// <c>var h = new ScopeMouseHandler(obj.Input); obj.Input.Manager.RegisterHandler(h);</c>
/// </para>
/// </summary>
public class ScopeMouseHandler : MouseHandler
{
    private readonly ScopeInputContext ctx;
    private readonly HashSet<MouseButton> pressing = [];

    public ScopeMouseHandler(ScopeInputManager manager)
    {
        ctx = new ScopeInputContext(manager ?? throw new ArgumentNullException(nameof(manager)));
    }

    /// <summary>拾取上下文（所属对象、当前指针射线、命中判断）。</summary>
    public ScopeInputContext Context => ctx;

    /// <summary>指针（射线）当前是否压在所属对象上（不含按下捕获）。</summary>
    private bool hovered;

    public bool Hovered
    {
        get
        {
            lock (FrameworkSync.Gate)
                return hovered;
        }
        private set
        {
            lock (FrameworkSync.Gate)
                hovered = value;
        }
    }

    /// <summary>最近一次命中（Hovered 或按下捕获期间有效）。</summary>
    private ScopeHit lastHit;

    public ScopeHit LastHit
    {
        get
        {
            lock (FrameworkSync.Gate)
                return lastHit;
        }
        private set
        {
            lock (FrameworkSync.Gate)
                lastHit = value;
        }
    }

    /// <summary>指针在对象上移动。</summary>
    public event Action<ScopeMouseHandler, ScopeHit> HitMove;

    /// <summary>指针离开对象。</summary>
    public event Action<ScopeMouseHandler, ScopeHit> HitLeave;

    /// <summary>在对象上按下按键。</summary>
    public event Action<ScopeMouseHandler, ScopeHit, MouseButton> HitDown;

    /// <summary>松开按键（按下时命中的对象，拖出界也会收到）。</summary>
    public event Action<ScopeMouseHandler, ScopeHit, MouseButton> HitUp;

    /// <summary>在对象上滚轮。</summary>
    public event Action<ScopeMouseHandler, ScopeHit> HitWheel;

    /// <summary>接收条件：有按下的捕获，或当前射线命中所属对象。</summary>
    protected override bool AcceptEvent(IWindowEvent evt) =>
        AnyButtonDown || Hovered || ctx.TryHitOwner(out _);

    /// <inheritdoc/>
    public override bool Handle(IWindowEvent evt)
    {
        if (!AcceptEvent(evt))
            return false;

        bool hit = ctx.TryHitOwner(out var h);

        switch (evt)
        {
            case MouseMotionEvent:
                if (hit)
                {
                    LastHit = h;
                    Hovered = true;
                    HitMove?.Invoke(this, h);
                }
                else if (Hovered)
                {
                    Hovered = false;
                    HitLeave?.Invoke(this, LastHit);
                }
                break;

            case MouseButtonEvent b:
                if (b.IsDown)
                {
                    if (!hit)
                        break;
                    if (pressing.Add(b.Button))
                    {
                        LastHit = h;
                        HitDown?.Invoke(this, h, b.Button);
                    }
                }
                else if (pressing.Remove(b.Button))
                {
                    // 松开：不管现在还在不在对象上，都发给按下的那个
                    HitUp?.Invoke(this, hit ? h : LastHit, b.Button);
                }
                break;

            case MouseWheelEvent:
                if (hit)
                {
                    LastHit = h;
                    HitWheel?.Invoke(this, h);
                }
                break;
        }

        // 基类维护按键 / 光标状态，并照常发出它自己的 CursorDown/CursorUp/MouseMove 事件
        base.Handle(evt);
        return true;
    }
}
