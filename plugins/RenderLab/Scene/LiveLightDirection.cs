using System.Numerics;
using Camera = FFXIVClientStructs.FFXIV.Client.Graphics.Render.Camera;
using RenderManager = FFXIVClientStructs.FFXIV.Client.Graphics.Render.Manager;

namespace RenderLab.Scene;

internal static class LiveLightDirection
{
    public static unsafe float[]? Copy()
    {
        var renderer=RenderManager.Instance();
        if (renderer==null) return null;
        ref var view=ref renderer->Views[(int)RenderManager.RenderViews.Main];
        // The standalone EnvManager camera can remain an identity camera.
        // Require agreement between two cameras in the main view's directional
        // cascades, never use an omni-shadow or the main perspective camera.
        Span<Vector3> rays=stackalloc Vector3[4];
        int count=0;
        for (int i=0;i<4;++i)
        {
            var sub=view.SubViews[i];
            if (sub.Flags==0 || Read(sub.Camera) is not { } ray) continue;
            for (int j=0;j<count;++j)
                if (Vector3.Dot(rays[j],ray)>.999f)
                    return [ray.X,ray.Y,ray.Z];
            rays[count++]=ray;
        }
        return null;
    }

    private static unsafe Vector3? Read(Camera* shadow)
    {
        if (shadow == null) return null;
        var m = shadow->ViewMatrix;
        var p = shadow->ProjectionMatrix;
        // Accept an orthographic projection, including reversed Z. Reject
        // zero/uninitialized matrices and perspective local-light views.
        static bool Ortho(FFXIVClientStructs.FFXIV.Common.Math.Matrix4x4 p) =>
            float.IsFinite(p.M11) && float.IsFinite(p.M22) && float.IsFinite(p.M33) &&
            MathF.Abs(p.M11)>1e-7f && MathF.Abs(p.M22)>1e-7f && MathF.Abs(p.M33)>1e-8f &&
            MathF.Abs(p.M34)<1e-4f && MathF.Abs(p.M44-1f)<1e-3f;
        // On the active cascades the primary projection is the camera
        // perspective default; the second matrix is the shadow projection.
        if (!Ortho(p) && !Ortho(shadow->ProjectionMatrix2)) return null;
        return FromBasis(new(m.M11,m.M21,m.M31), new(m.M12,m.M22,m.M32), new(m.M13,m.M23,m.M33));
    }

    internal static Vector3? FromBasis(Vector3 x, Vector3 y, Vector3 z)
    {
        static bool Unit(Vector3 v) => MathF.Abs(v.LengthSquared()-1f)<.025f;
        if (!Unit(x) || !Unit(y) || !Unit(z) || MathF.Abs(Vector3.Dot(x,y))>.025f ||
            MathF.Abs(Vector3.Dot(x,z))>.025f || MathF.Abs(Vector3.Dot(y,z))>.025f ||
            MathF.Abs(z.Y)<.005f) return null;
        // Projected sun/moon rays travel down. This also disambiguates the
        // forward sign of a right-handed or reversed-depth view basis.
        return Vector3.Normalize(z.Y>0 ? -z : z);
    }
}
