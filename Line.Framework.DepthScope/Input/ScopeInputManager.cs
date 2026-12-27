using System.Numerics;
using Line.Framework.DepthScope.Scene;
using Line.Framework.IO;
using Line.Framework.UI;

namespace Line.Framework.DepthScope.Input;

/// <summary>UI 空间指针坐标 → Scope 世界射线；指针在视口外 / 没有相机时返回 false。</summary>
/// <param name="uiPoint">UI 空间的指针坐标（已按 <see cref="ScopeInputManager.IngressScale"/> 换算）</param>
/// <param name="ray">对应的世界射线</param>
public delegate bool ScopeRayLookup(Vector2 uiPoint, out ScopeRay ray);

/// <summary>
/// 3D 的对象级输入管理器：与 UI 的 <c>UIInputManager</c> 同构 ——
/// 每个 <see cref="ScopeObject"/> 一个（挂自己的 <see cref="InputManager"/> 与处理器表），
/// 父子之间用 <see cref="SetParent"/> 串成树，根（<see cref="Scope"/>）通过
/// <see cref="ConnectTo"/> 接到输入源并带一个「UI 指针 → Scope 射线」的换算器。
/// <para>
/// <b>边界换算都在这里</b>：UI 事件先按 <see cref="IngressScale"/> 换算到 UI 空间；
/// 处理器要判断「指针是否命中我的对象」时，用 <see cref="TryGetPointerRay"/> 走换算器得到射线，
/// 再交给 <c>Scope.TryPick</c> 做拾取（最近的那个对象才算命中）。
/// </para>
/// </summary>
public sealed class ScopeInputManager
{
    private readonly List<ScopeInputManager> children = [];
    private readonly object childGate = new();

    private InputManager source;
    private ScopeRayLookup rayLookup;
    private Func<Vector2?> pointerPosition;
    private Vector2 pointerPoint;
    private bool hasPointer;

    public ScopeInputManager(ScopeObject owner)
    {
        Owner = owner ?? throw new ArgumentNullException(nameof(owner));
        Manager = new InputManager();
    }

    /// <summary>所属 3D 对象。</summary>
    public ScopeObject Owner { get; }

    /// <summary>本级处理器表（注册、分发用）。</summary>
    public InputManager Manager { get; }

    /// <summary>父级输入管理器；根节点为 <c>null</c>。</summary>
    private ScopeInputManager _parent;

    public ScopeInputManager Parent
    {
        get
        {
            lock (FrameworkSync.Gate)
                return _parent;
        }
        private set
        {
            lock (FrameworkSync.Gate)
                _parent = value;
        }
    }

    /// <summary>已创建的子级管理器。</summary>
    public IReadOnlyList<ScopeInputManager> Children
    {
        get
        {
            lock (FrameworkSync.Gate)
                return children.ToArray();
        }
    }

    /// <summary>根级接入的坐标缩放（窗口/UI 空间 → 本树用的坐标）。</summary>
    private float _ingressScale = 1f;

    public float IngressScale
    {
        get
        {
            lock (FrameworkSync.Gate)
                return _ingressScale;
        }
        set
        {
            lock (FrameworkSync.Gate)
                _ingressScale = value;
        }
    }

    /// <summary>只接收本级处理器声明能处理的事件。</summary>
    private bool _onlyHandledEvents;

    public bool OnlyHandledEvents
    {
        get
        {
            lock (FrameworkSync.Gate)
                return _onlyHandledEvents;
        }
        set
        {
            lock (FrameworkSync.Gate)
                _onlyHandledEvents = value;
        }
    }

    /// <summary>是否接收某个事件；返回 false 时本级及其子树都收不到。</summary>
    private Func<ScopeInputManager, IWindowEvent, bool> _acceptEvent;

    public Func<ScopeInputManager, IWindowEvent, bool> AcceptEvent
    {
        get
        {
            lock (FrameworkSync.Gate)
                return _acceptEvent;
        }
        set
        {
            lock (FrameworkSync.Gate)
                _acceptEvent = value;
        }
    }

    /// <summary>
    /// 当前 UI 指针坐标：有 pointerPosition 提供者时用它（实时虚拟指针，程序改光标位置也能立刻反映），
    /// 否则退回最近一次事件的坐标。
    /// </summary>
    public Vector2 PointerPoint
    {
        get
        {
            lock (FrameworkSync.Gate)
                return pointerPosition?.Invoke() ?? pointerPoint;
        }
    }

    /// <summary>是否已经能拿到指针位置（收到过事件，或提供了 pointerPosition）。</summary>
    public bool HasPointer
    {
        get
        {
            lock (FrameworkSync.Gate)
                return hasPointer || pointerPosition != null;
        }
    }

    /// <summary>
    /// 把根管理器接到输入源上：订阅 <see cref="InputManager.RawEvent"/>，
    /// 事件按 <see cref="IngressScale"/> 换算到 UI 空间后进入本级分发。
    /// </summary>
    /// <param name="source">输入源（通常是 <c>InputModule.Input</c>）</param>
    /// <param name="rayLookup">UI 指针 → Scope 世界射线的换算器（一般由 ScopeView 提供）</param>
    /// <param name="ingressScale">窗口/UI 坐标的缩放</param>
    /// <param name="pointerPosition">可选：相对鼠标模式下的权威指针 UI 坐标</param>
    public void ConnectTo(
        InputManager source,
        ScopeRayLookup rayLookup,
        float ingressScale = 1f,
        Func<Vector2?> pointerPosition = null
    )
    {
        lock (FrameworkSync.Gate)
        {
            IngressScale = ingressScale;
            this.pointerPosition = pointerPosition;
            this.rayLookup = rayLookup;

            if (ReferenceEquals(this.source, source))
                return;

            Disconnect();
            this.source = source;
            if (source != null)
                source.RawEvent += HandleSourceEvent;
        }
    }

    /// <summary>断开输入源。</summary>
    public void Disconnect()
    {
        lock (FrameworkSync.Gate)
        {
            if (source == null)
                return;
            source.RawEvent -= HandleSourceEvent;
            source = null;
        }
    }

    /// <summary>挂到父级管理器下；传 <c>null</c> 表示成为根。</summary>
    public void SetParent(ScopeInputManager parent)
    {
        lock (FrameworkSync.Gate)
        {
            if (ReferenceEquals(Parent, parent))
                return;
            Parent?.RemoveChild(this);
            Parent = parent;
            parent?.AddChild(this);
        }
    }

    /// <summary>本级或任一子级是否需要这个事件。</summary>
    public bool InterestedIn(IWindowEvent evt)
    {
        if (evt == null)
            return false;
        lock (FrameworkSync.Gate)
        {
            if (!OnlyHandledEvents || Manager.HandlesEvent(evt))
                return true;
            foreach (var child in Children)
                if (child.InterestedIn(evt))
                    return true;
            return false;
        }
    }

    /// <summary>分发一个事件：本级处理器 → 所有接受事件的子级。</summary>
    public bool Dispatch(IWindowEvent evt)
    {
        if (evt == null)
            return false;
        lock (FrameworkSync.Gate)
        {
            if (AcceptEvent is { } accept && !accept(this, evt))
                return false;

            bool localWanted = !OnlyHandledEvents || Manager.HandlesEvent(evt);
            bool handled = localWanted && Manager.TryDispatch(evt);

            foreach (var child in Children)
            {
                if (!child.InterestedIn(evt))
                    continue;
                child.Dispatch(evt);
            }

            return handled;
        }
    }

    /// <summary>
    /// 把当前指针（最近一次事件的 UI 坐标）换算成 Scope 世界射线。
    /// 没接入换算器、没收到过指针、指针在视口外或没有相机时返回 false。
    /// <para>
    /// 换算器与指针位置只挂在根管理器上（<see cref="ConnectTo"/> 的那一级），
    /// 子级沿 <see cref="Parent"/> 链找到它再用。
    /// </para>
    /// </summary>
    public bool TryGetPointerRay(out ScopeRay ray)
    {
        lock (FrameworkSync.Gate)
        {
            ray = default;

            var m = this;
            while (m != null && (m.rayLookup == null || !m.HasPointer))
                m = m.Parent;

            if (m == null)
                return false;

            return m.rayLookup(m.PointerPoint, out ray);
        }
    }

    private void HandleSourceEvent(IWindowEvent evt)
    {
        lock (FrameworkSync.Gate)
        {
            // 窗口/UI 坐标 → UI 空间（与 UI 的 UIInputManager 用同一套换算）
            IWindowEvent scaled = UIEventTransform.Scale(evt, IngressScale, pointerPosition);

            pointerPoint = scaled switch
            {
                Line.Framework.IO.Events.MouseMotionEvent m => m.Position,
                Line.Framework.IO.Events.MouseButtonEvent b => b.Position,
                Line.Framework.IO.Events.MouseWheelEvent w => w.MousePosition,
                Line.Framework.IO.Events.TouchEvent t => t.Position,
                Line.Framework.IO.Events.PenEvent p => p.Position,
                _ => pointerPoint,
            };
            hasPointer = true;

            // 点击聚焦（与 UI 的点击聚焦对称）：按下的那一刻把焦点交给射线命中的对象，
            // 点空则清空位置焦点。只有接了换算器的根管理器（Owner 是 Scope）才做。
            if (evt is Line.Framework.IO.Events.MouseButtonEvent { IsDown: true } && Owner is Scope clickScope)
            {
                if (TryGetPointerRay(out var ray))
                    clickScope.FocusAt(ray);
                else
                    clickScope.ClearFocusPosition();
            }

            Dispatch(scaled);
        }
    }

    private void AddChild(ScopeInputManager child)
    {
        lock (FrameworkSync.Gate)
        {
            if (!children.Contains(child))
                children.Add(child);
        }
    }

    private void RemoveChild(ScopeInputManager child)
    {
        lock (FrameworkSync.Gate)
            children.Remove(child);
    }
}
