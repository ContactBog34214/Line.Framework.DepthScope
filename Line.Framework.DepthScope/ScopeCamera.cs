using System.Numerics;

namespace Line.Framework.DepthScope;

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
    private Vector3 position;
    private Vector3 rotation;
    private float fieldOfView = 60f;
    private float near = 1f;
    private float far = 10000f;

    /// <summary>本相机的版本号：参数每变一次 +1。</summary>
    public long Version => version;

    /// <summary>世界空间位置。</summary>
    public Vector3 Position
    {
        get => position;
        set
        {
            if (position == value)
                return;
            position = value;
            version++;
        }
    }

    /// <summary>三向旋转（度）：X / Y / Z，按 Z→Y→X 依次绕世界轴旋转。</summary>
    public Vector3 Rotation
    {
        get => rotation;
        set
        {
            if (rotation == value)
                return;
            rotation = value;
            version++;
        }
    }

    /// <summary>纵向视场角（度）。</summary>
    public float FieldOfView
    {
        get => fieldOfView;
        set
        {
            float v = Math.Clamp(value, 1f, 179f);
            if (fieldOfView == v)
                return;
            fieldOfView = v;
            version++;
        }
    }

    /// <summary>近裁剪面距离（与 Scope 坐标同单位，必须 &gt; 0）。</summary>
    public float Near
    {
        get => near;
        set
        {
            float v = MathF.Max(value, 0.001f);
            if (near == v)
                return;
            near = v;
            version++;
        }
    }

    /// <summary>远裁剪面距离（必须大于 <see cref="Near"/>）。</summary>
    public float Far
    {
        get => far;
        set
        {
            float v = MathF.Max(value, near + 0.001f);
            if (far == v)
                return;
            far = v;
            version++;
        }
    }

    /// <summary>
    /// 相机朝向（世界空间单位向量）。默认（旋转为零）时是 +Z（朝屏幕里）。
    /// </summary>
    public Vector3 Forward
    {
        get
        {
            // 直接复用与 GetWorldMatrix 相同的旋转顺序，避免两处公式各写各的
            const float Deg2Rad = MathF.PI / 180f;
            Matrix4x4 rot =
                Matrix4x4.CreateRotationZ(rotation.Z * Deg2Rad)
                * Matrix4x4.CreateRotationY(rotation.Y * Deg2Rad)
                * Matrix4x4.CreateRotationX(rotation.X * Deg2Rad);
            return Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitZ, rot));
        }
    }

    /// <summary>相机世界矩阵（仅平移与旋转，无缩放）。</summary>
    internal Matrix4x4 GetWorldMatrix()
    {
        const float Deg2Rad = MathF.PI / 180f;
        return Matrix4x4.CreateRotationZ(rotation.Z * Deg2Rad)
            * Matrix4x4.CreateRotationY(rotation.Y * Deg2Rad)
            * Matrix4x4.CreateRotationX(rotation.X * Deg2Rad)
            * Matrix4x4.CreateTranslation(position);
    }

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

    /// <summary>视图 × 投影矩阵（行向量约定：<c>v * ViewProjection</c>）。</summary>
    internal Matrix4x4 GetViewProjection(Vector2 viewportSize)
    {
        var world = GetWorldMatrix();
        Matrix4x4 view;
        if (!Matrix4x4.Invert(world, out view))
            view = Matrix4x4.Identity;

        float aspect = viewportSize.Y > 0.001f
            ? viewportSize.X / viewportSize.Y
            : 1f;
        float t = MathF.Tan(fieldOfView * (MathF.PI / 180f) * 0.5f);
        float f = far;
        float n = near;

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
