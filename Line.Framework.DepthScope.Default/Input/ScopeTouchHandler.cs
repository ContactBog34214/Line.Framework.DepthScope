using Line.Framework.Default.IO.Input;
using Line.Framework.DepthScope.Input;
using Line.Framework.DepthScope.Scene;
using Line.Framework.IO;
using Line.Framework.IO.Events;

namespace Line.Framework.DepthScope.Input;

/// <summary>
/// 3D 对象上的触摸处理器（对应 UI 的 <c>UITouchHandler</c>）：
/// 手指按下的位置（射线）命中且是最近命中的对象才接收；
/// 按下后该手指拖出界仍继续收 Moved / Up。
/// </summary>
public class ScopeTouchHandler : TouchHandler
{
    private readonly ScopeInputContext ctx;
    private readonly HashSet<ulong> pressing = [];

    public ScopeTouchHandler(ScopeInputManager manager)
    {
        ctx = new ScopeInputContext(manager ?? throw new ArgumentNullException(nameof(manager)));
    }

    /// <summary>拾取上下文（所属对象、当前指针射线、命中判断）。</summary>
    public ScopeInputContext Context => ctx;

    /// <summary>手指按在本对象上。</summary>
    public event Action<ScopeTouchHandler, int, ScopeHit> HitDown;

    /// <summary>按下中的手指在本对象上移动。</summary>
    public event Action<ScopeTouchHandler, int, ScopeHit> HitMove;

    /// <summary>松开/取消（按下时的对象；拖出界也会收到）。</summary>
    public event Action<ScopeTouchHandler, int, ScopeHit> HitUp;

    /// <summary>接收条件：有按下的手指，或当前射线命中所属对象。</summary>
    protected override bool AcceptEvent(IWindowEvent evt) =>
        Touches.Count > 0 || ctx.TryHitOwner(out _);

    /// <inheritdoc/>
    public override bool Handle(IWindowEvent evt)
    {
        if (evt is not TouchEvent e)
            return false;

        if (!AcceptEvent(e))
            return false;

        bool hit = ctx.TryHitOwner(out var h);
        ulong id = (ulong)e.FingerId;
        int finger = (int)e.FingerId;

        switch (e.Phase)
        {
            case TouchPhase.Began:
                if (hit && pressing.Add(id))
                    HitDown?.Invoke(this, finger, h);
                break;

            case TouchPhase.Moved:
                if (pressing.Contains(id))
                    HitMove?.Invoke(this, finger, hit ? h : default);
                break;

            case TouchPhase.Ended:
            case TouchPhase.Canceled:
                if (pressing.Remove(id))
                    HitUp?.Invoke(this, finger, hit ? h : default);
                break;
        }

        // 基类维护多点触摸表并照常发它自己的 Finger*/Cursor* 事件
        base.Handle(evt);
        return true;
    }
}
