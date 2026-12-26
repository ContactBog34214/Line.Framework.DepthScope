using System.Numerics;
using Line.Framework.DepthScope.Objects;
using Line.Framework.DepthScope.Scene;
using Line.Framework.IO;
using Line.Framework.IO.Events;

namespace Line.Framework.DepthScope.Input;

/// <summary>
/// 把 Scope 上的命中（<see cref="ScopeHit.UV"/>）换算成内部 2D UI 的输入事件，
/// 派发进 <see cref="ScopeScreen"/> 的 UI 子树（<c>ScopeScreen.Root.Input.UIManager</c>）。
/// <para>
/// 换算链：射线命中屏幕四边形 → UV → 乘以屏幕离屏分辨率 → 内部 UI 像素坐标；
/// 点击时同步把内部 UI 的焦点给到该点处的控件（等价于 UI 的点击聚焦）。
/// </para>
/// </summary>
public sealed class ScopeScreenMouseHandler : ScopeMouseHandler
{
    private const float ClickSlop = 6f;

    private readonly ScopeScreen screen;
    private Vector2 lastUiPoint;
    private Vector2 pressPoint;
    private bool pressActive;

    public ScopeScreenMouseHandler(ScopeInputManager manager, ScopeScreen screen)
        : base(manager)
    {
        this.screen = screen ?? throw new ArgumentNullException(nameof(screen));

        HitMove += (_, h) =>
        {
            Vector2 p = ToUi(h);
            screen.SetPointer(true, h.UV);
            Dispatch(new MouseMotionEvent(null, TimeSpan.Zero, p, p - lastUiPoint, default));
            lastUiPoint = p;
        };

        HitLeave += (_, _) => screen.SetPointer(false, screen.PointerUV);

        HitDown += (_, h, button) =>
        {
            Vector2 p = ToUi(h);
            screen.SetPointer(true, h.UV);
            pressPoint = p;
            pressActive = true;
            lastUiPoint = p;
            Dispatch(new MouseButtonEvent(null, TimeSpan.Zero, button, true, p, 1));
        };

        HitUp += (_, h, button) =>
        {
            Vector2 p = ToUi(h);
            Dispatch(new MouseButtonEvent(null, TimeSpan.Zero, button, false, p, 1));
            lastUiPoint = p;

            // 点击（按下到松开移动很小）→ 请求把内部 UI 的焦点交给该点命中的控件
            // （RequestFocus：线程安全队列，渲染线程下一帧开头统一 FocusAt）
            if (pressActive && Vector2.Distance(p, pressPoint) <= ClickSlop)
                screen.Root.RequestFocus(p);
            pressActive = false;
        };
    }

    /// <inheritdoc/>
    public override bool Handle(IWindowEvent evt)
    {
        bool handled = base.Handle(evt);

        if (handled && evt is MouseWheelEvent w)
        {
            // 滚轮也要刷新屏上的指针状态（UI 控件可能用 PointerUV 对应的位置判断命中）
            screen.SetPointer(true, LastHit.UV);
            Dispatch(
                new MouseWheelEvent(null, TimeSpan.Zero, w.Delta, w.IsFlipped, ToUi(LastHit))
            );
        }

        return handled;
    }

    private Vector2 ToUi(ScopeHit hit)
    {
        Vector2 res = screen.LastResolution;
        return new Vector2(hit.UV.X * res.X, hit.UV.Y * res.Y);
    }

    private void Dispatch(IWindowEvent evt) => screen.Root?.Input?.UIManager?.Dispatch(evt);
}
