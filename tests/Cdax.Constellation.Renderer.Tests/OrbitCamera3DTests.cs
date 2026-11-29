using Cdax.Constellation.Renderer.Core;

namespace Cdax.Constellation.Renderer.Tests;

public class OrbitCamera3DTests
{
    private static float Dist((float X, float Y, float Z) a, float x, float y, float z) =>
        MathF.Sqrt(((a.X - x) * (a.X - x)) + ((a.Y - y) * (a.Y - y)) + ((a.Z - z) * (a.Z - z)));

    [Fact]
    public void EyeStaysAtDistanceFromTarget_WhileOrbiting()
    {
        var camera = new OrbitCamera3D();
        camera.CenterOn(1f, 2f, 3f);
        camera.Dolly(0.5f);
        float expected = camera.Distance;

        camera.Orbit(120f, -40f);
        camera.Orbit(-300f, 90f);

        Assert.Equal(expected, Dist(camera.Eye, 1f, 2f, 3f), 3);
    }

    [Fact]
    public void Pitch_IsClampedBeforeThePole()
    {
        var camera = new OrbitCamera3D();
        camera.Orbit(0f, 1_000_000f);
        Assert.Equal(OrbitCamera3D.MaxPitch, camera.Pitch);
        camera.Orbit(0f, -2_000_000f);
        Assert.Equal(-OrbitCamera3D.MaxPitch, camera.Pitch);
    }

    [Fact]
    public void Dolly_ScalesDistance_AndNeverReachesZero()
    {
        var camera = new OrbitCamera3D();
        float before = camera.Distance;
        camera.Dolly(2f);
        Assert.Equal(before * 2f, camera.Distance, 3);
        for (int i = 0; i < 200; i++)
        {
            camera.Dolly(0.1f);
        }

        Assert.Equal(OrbitCamera3D.MinDistance, camera.Distance);
        Assert.Throws<ArgumentOutOfRangeException>(() => camera.Dolly(0f));
    }

    [Fact]
    public void Pan_KeepsTheTargetPointUnderThePointer()
    {
        var camera = new OrbitCamera3D();
        camera.Orbit(40f, 25f);
        const int W = 800;
        const int H = 600;
        PerspectiveCamera3D before = camera.ToPerspective();
        ProjectionView viewBefore = ProjectionView.ForCamera3D(before, W, H);
        Assert.True(viewBefore.TryProject(camera.TargetX, camera.TargetY, camera.TargetZ, out float bx, out float by));

        float oldX = camera.TargetX;
        float oldY = camera.TargetY;
        float oldZ = camera.TargetZ;
        camera.Pan(60f, -30f, H);
        ProjectionView viewAfter = ProjectionView.ForCamera3D(camera.ToPerspective(), W, H);

        // The world point that was at the screen centre must now sit 60 px right and 30 px up from the centre.
        Assert.True(viewAfter.TryProject(oldX, oldY, oldZ, out float ax, out float ay));
        Assert.Equal(bx + 60f, ax, 1);
        Assert.Equal(by - 30f, ay, 1);
    }

    [Fact]
    public void Frame_FitsASphereInTheViewport()
    {
        var camera = new OrbitCamera3D();
        camera.Frame(10f, 0f, -5f, 50f);
        ProjectionView view = ProjectionView.ForCamera3D(camera.ToPerspective(), 800, 800);

        Assert.Equal(0, view.Outcode(10f, 0f, -5f));
        Assert.Equal(0, view.Outcode(10f, 49f, -5f));
        Assert.Equal(0, view.Outcode(10f, -49f, -5f));
    }

    [Fact]
    public void ToPerspective_UsesReversedInfiniteFar()
    {
        PerspectiveCamera3D p = new OrbitCamera3D().ToPerspective();
        Assert.True(p.ReversedZ);
        Assert.True(float.IsPositiveInfinity(p.Far));
        Assert.True(p.Near > 0f);
    }
}
