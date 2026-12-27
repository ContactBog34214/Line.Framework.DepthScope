using System.Buffers;
using System.Numerics;
using Line.Framework.DepthScope.Scene;
using Line.Framework.Types;

namespace Line.Framework.DepthScope.Graphics;

/// <summary>
/// 3D 顶点裁剪：对三角形做 Sutherland–Hodgman 裁剪（逐个平面对凸体裁剪区求交），
/// 对应 UI 的 <c>VertexClipper</c>（用 2D 裁剪多边形裁四边形）。
/// <para>
/// 完全在外的三角形整片剔除；被平面穿过的三角形沿交点<b>截断</b>，
/// 交点处的法线 / 顶点色 / UV 按距离线性插值；裁后的多边形按扇形重新拆成三角形
/// （保持原绕序，不会因为裁剪丢半边）。坐标是 float（已经是相机相对空间），
/// 平面求值是 double。
/// </para>
/// </summary>
public static class ScopeVertexClipper
{
    /// <summary>
    /// 把一个三角形裁到 <paramref name="clip"/> 里并写入 <paramref name="output"/>。
    /// <paramref name="clip"/> 必须是已换算到顶点所在空间的裁剪区（无裁剪时直接原样输出）。
    /// </summary>
    public static void ClipTriangle(
        in ScopeVertex a,
        in ScopeVertex b,
        in ScopeVertex c,
        in ScopeClipVolume clip,
        ScopeVertexSink output
    )
    {
        if (!clip.HasClip)
        {
            output.Triangle(a, b, c);
            return;
        }
        if (clip.IsEmpty)
            return;

        ReadOnlySpan<ScopeClipPlane> planes = clip.Planes;

        // 快速判：全在内部（最常见）直接原样输出；全在外侧同一平面直接剔除
        bool allInside = true;
        for (int p = 0; p < planes.Length; p++)
        {
            double da = planes[p].SignedDistance(a.Position);
            double db = planes[p].SignedDistance(b.Position);
            double dc = planes[p].SignedDistance(c.Position);

            if (da > 0d && db > 0d && dc > 0d)
                return; // 整片在这个平面外侧 → 剔除
            if (da > 0d || db > 0d || dc > 0d)
                allInside = false;
        }
        if (allInside)
        {
            output.Triangle(a, b, c);
            return;
        }

        // 逐平面裁剪凸多边形：顶点数上限 = 3 + 平面数
        int capacity = 3 + planes.Length;
        ScopeVertex[] polyA = ArrayPool<ScopeVertex>.Shared.Rent(capacity);
        ScopeVertex[] polyB = ArrayPool<ScopeVertex>.Shared.Rent(capacity);
        try
        {
            polyA[0] = a;
            polyA[1] = b;
            polyA[2] = c;
            int count = 3;

            for (int p = 0; p < planes.Length && count > 0; p++)
            {
                ScopeClipPlane plane = planes[p];
                int outCount = 0;
                for (int i = 0; i < count; i++)
                {
                    ScopeVertex cur = polyA[i];
                    ScopeVertex next = polyA[(i + 1) % count];
                    double dCur = plane.SignedDistance(cur.Position);
                    double dNext = plane.SignedDistance(next.Position);

                    bool curInside = dCur <= 0d;
                    bool nextInside = dNext <= 0d;

                    if (curInside)
                        polyB[outCount++] = cur;

                    if (curInside != nextInside)
                    {
                        double denom = dCur - dNext;
                        double t = Math.Abs(denom) > 1e-12 ? dCur / denom : 0d;
                        polyB[outCount++] = Lerp(cur, next, t);
                    }
                }

                (polyA, polyB) = (polyB, polyA);
                count = outCount;
            }

            // 多边形 → 三角形扇形（保持绕序）
            for (int i = 1; i + 1 < count; i++)
                output.Triangle(polyA[0], polyA[i], polyA[i + 1]);
        }
        finally
        {
            ArrayPool<ScopeVertex>.Shared.Return(polyA);
            ArrayPool<ScopeVertex>.Shared.Return(polyB);
        }
    }

    /// <summary>沿边线性插值（位置 / 法线 / 颜色 / UV）。</summary>
    private static ScopeVertex Lerp(in ScopeVertex a, in ScopeVertex b, double t)
    {
        float f = (float)t;
        return new ScopeVertex(
            Vector3.Lerp(a.Position, b.Position, f),
            Vector3.Lerp(a.Normal, b.Normal, f),
            new RgbaFloat(
                a.Color.R + (b.Color.R - a.Color.R) * f,
                a.Color.G + (b.Color.G - a.Color.G) * f,
                a.Color.B + (b.Color.B - a.Color.B) * f,
                a.Color.A + (b.Color.A - a.Color.A) * f
            ),
            Vector2.Lerp(a.UV, b.UV, f),
            Vector3.Lerp(a.Material, b.Material, f)
        );
    }
}
