using Line.Framework.Default.IO.Input;
using Line.Framework.DepthScope.Input;
using Line.Framework.IO;

namespace Line.Framework.DepthScope.Input;

/// <summary>
/// 3D 对象上的键盘处理器（对应 UI 的 <c>UIKeyboardHandler</c>）：
/// 只有所属对象（或其后代）在 Scope 的焦点链上才接收键盘 / 文本事件。
/// <para>
/// 用法照 UI：<c>var k = new ScopeKeyboardHandler(obj.Input);
/// obj.Input.Manager.RegisterHandler(k); k.KeyDown += ...;</c>
/// 焦点链由 <c>Scope.FocusAt</c> / <c>SetFocusPosition</c> / 常焦点维护，
/// 点击命中的对象会由输入层自动成为位置焦点。
/// </para>
/// </summary>
public sealed class ScopeKeyboardHandler : KeyboardHandler
{
    private readonly ScopeInputContext ctx;

    public ScopeKeyboardHandler(ScopeInputManager manager)
    {
        ctx = new ScopeInputContext(manager ?? throw new ArgumentNullException(nameof(manager)));
    }

    /// <summary>所属对象、指针射线、焦点判断。</summary>
    public ScopeInputContext Context => ctx;

    /// <summary>只有所属对象（或其后代）在焦点链上才接收。</summary>
    protected override bool AcceptEvent(IWindowEvent evt) => ctx.IsOwnerFocused;
}
