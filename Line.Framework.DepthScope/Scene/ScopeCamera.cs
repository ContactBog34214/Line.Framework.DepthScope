using System.Numerics;
using Line.Framework.Types;

namespace Line.Framework.DepthScope.Scene;

/// <summary>
/// 相机：位置 + 三向旋转 + 透视参数。默认朝 +Z（朝屏幕里）看。
/// <para>
/// 投影到达 NDC 的 y 轴按框架统一约定为「向上」，这里把世界坐标的 +Y（向下）取反。
/// 深度映射到 [0,1]（近 0 远 1），与 <c>ClearDepthTarget(1)</c> + LessOrEqual 配套。
/// </para>
/// </summary>
public sealed class ScopeCamera
{
    private long version;
    private DynamicValue<Vector3> position = new(Vector3.Zero);
    private DynamicValue<Vector3> rotation = new(Vector3.Zero);
    private DynamicValue<float> fieldOfView = new(60f);
    private DynamicValue<float> near = new(1f);
    private DynamicValue<float> far = new(10000f);

    /// <summary>本相机的版本号：参数每变一次 +1。</summary>
    public long Version => version;

    /// <summary>世界空间位置。</summary>
    public DynamicValue<Vector3> Position
    {
        get => position;
        set
        {
            if (ReferenceEquals(position, value))
                return;
            if (position != null)
                position.OnChange -= HandleChanged;
            position = value ?? new(Vector3.Zero);
            position.OnChange += HandleChanged;
            version++;
        }
    }

    /// <summary>
    /// 三向旋转（度）：依次绕 X（俯仰）、Y（水平转向）、Z（滚转）旋转。
    /// <para>所以 <c>(俯仰, 水平角, 0)</c> 就是第一人称相机：转向不会带出倾侧。</para>
    /// </summary>
    public DynamicValue<Vector3> Rotation
    {
        get => rotation;
        set
        {
            if (ReferenceEquals(rotation, value))
                return;
            if (rotation != null)
                rotation.OnChange -= HandleChanged;
            rotation = value ?? new(Vector3.Zero);
            rotation.OnChange += HandleChanged;
            version++;
        }
    }

    /// <summary>纵向视场角（度，取值时会夹到 1..179）。</summary>
    public DynamicValue<float> FieldOfView
    {
        get => fieldOfView;
        set
        {
            if (ReferenceEquals(fieldOfView, value))
                return;
            if (fieldOfView != null)
                fieldOfView.OnChange -= HandleChanged;
            fieldOfView = value ?? new(60f);
            fieldOfView.OnChange += HandleChanged;
            version++;
        }
    }

    /// <summary>近裁剪面距离（与 Scope 坐标同单位，取值时至少 0.001）。</summary>
    public DynamicValue<float> Near
    {
        get => near;
        set
        {
            if (ReferenceEquals(near, value))
                return;
            if (near != null)
                near.OnChange -= HandleChanged;
            near = value ?? new(1f);
            near.OnChange += HandleChanged;
            version++;
        }
    }

    /// <summary>远裁剪面距离（取值时保证大于 <see cref="Near"/>）。</summary>
    public DynamicValue<float> Far
    {
        get => far;
        set
        {
            if (ReferenceEquals(far, value))
                return;
            if (far != null)
                far.OnChange -= HandleChanged;
            far = value ?? new(10000f);
            far.OnChange += HandleChanged;
            version++;
        }
    }

    private void HandleChanged<T>(T _) => version++;

    /// <summary>
    /// 相机朝向（世界空间单位向量）。默认（旋转为零）时是 +Z（朝屏幕里）。
    /// </summary>
    public Vector3 Forward
    {
        get
        {
            // 与 GetWorldMatrix 共用同一个旋转矩阵，避免两处公式各写各的
            Vector3 f = Vector3.TransformNormal(
                Vector3.UnitZ,
                ScopeObject.RotationFromEuler(rotation.Value)
            );
            return Vector3.Normalize(f);
        }
    }

    /// <summary>相机世界矩阵（仅平移与旋转，无缩放）。</summary>
    internal Matrix4x4 GetWorldMatrix() =>
        ScopeObject.RotationFromEuler(rotation.Value) * Matrix4x4.CreateTranslation(position.Value);

    /// <summary>
    /// 世界坐标 → 视口像素坐标（左上原点、y 向下）。
    /// <para>
    /// 视口尺寸决定投影的宽高比，要和渲染该视口时传的像素尺寸一致。
    /// 点在相机背后（裁剪 w ≤ 0）时返回 false。
    /// </para>
    /// </summary>
    public bool TryProject(Vector2 viewportSize, Vector3 worldPosition, out Vector2 viewportPoint)
    {
        Matrix4x4 viewProjection = GetViewProjection(viewportSize);
        Vector4 clip = Vector4.Transform(new Vector4(worldPosition, 1f), viewProjection);
        if (clip.W <= 1e-5f)
        {
            viewportPoint = default;
            return false;
        }

        float ndcX = clip.X / clip.W;
        float ndcY = clip.Y / clip.W;

        viewportPoint = new Vector2(
            (ndcX * 0.5f + 0.5f) * viewportSize.X,
            (0.5f - ndcY * 0.5f) * viewportSize.Y
        );
        return true;
    }

    /// <summary>
    /// 视口像素坐标 → 世界空间射线（<see cref="TryProject"/> 的逆）。
    /// <para>射线起点在近裁剪面上，方向已归一化；投影矩阵不可逆时返回 false。</para>
    /// </summary>
    /// <param name="viewportPoint">视口内像素坐标（左上原点、y 向下）</param>
    /// <param name="viewportSize">视口像素尺寸（决定投影宽高比，要和渲染时一致）</param>
    /// <param name="ray">世界射线</param>
    public bool TryUnproject(Vector2 viewportPoint, Vector2 viewportSize, out ScopeRay ray)
    {
        ray = default;
        if (viewportSize.X <= 0f || viewportSize.Y <= 0f)
            return false;

        Matrix4x4 viewProjection = GetViewProjection(viewportSize);
        if (!Matrix4x4.Invert(viewProjection, out var inverse))
            return false;

        float ndcX = viewportPoint.X / viewportSize.X * 2f - 1f;
        float ndcY = 1f - viewportPoint.Y / viewportSize.Y * 2f;

        Vector4 near = Vector4.Transform(new Vector4(ndcX, ndcY, 0f, 1f), inverse);
        Vector4 far = Vector4.Transform(new Vector4(ndcX, ndcY, 1f, 1f), inverse);
        if (MathF.Abs(near.W) < 1e-8f || MathF.Abs(far.W) < 1e-8f)
            return false;

        Vector3 p0 = new Vector3(near.X, near.Y, near.Z) / near.W;
        Vector3 p1 = new Vector3(far.X, far.Y, far.Z) / far.W;
        Vector3 dir = p1 - p0;
        float len = dir.Length();
        if (len < 1e-8f)
            return false;

        ray = new ScopeRay(p0, dir / len);
        return true;
    }

    /// <summary>视图 × 投影矩阵（行向量约定：<c>v * ViewProjection</c>）。视口尺寸决定投影宽高比。</summary>
    public Matrix4x4 GetViewProjection(Vector2 viewportSize)
    {
        var world = GetWorldMatrix();
        Matrix4x4 view;
        if (!Matrix4x4.Invert(world, out view))
            view = Matrix4x4.Identity;

        float aspect = viewportSize.Y > 0.001f
            ? viewportSize.X / viewportSize.Y
            : 1f;
        float fov = Math.Clamp(fieldOfView.Value, 1f, 179f);
        float n = MathF.Max(near.Value, 0.001f);
        float f = MathF.Max(far.Value, n + 0.001f);
        float t = MathF.Tan(fov * (MathF.PI / 180f) * 0.5f);

        // 行向量：clip = v * P
        //   x: x / (aspect * tanHalf)
        //   y: -y / tanHalf（世界 +Y 向下 → NDC +Y 向上）
        //   z: z * f/(f-n) - n*f/(f-n)，w = z（相机沿 +Z 看）
        var proj = new Matrix4x4
        {
            M11 = 1f / (aspect * t),
            M22 = -1f / t,
            M33 = f / (f - n),
            M34 = 1f,
            M43 = -n * f / (f - n),
            M44 = 0f,
        };

        return view * proj;
    }
}
