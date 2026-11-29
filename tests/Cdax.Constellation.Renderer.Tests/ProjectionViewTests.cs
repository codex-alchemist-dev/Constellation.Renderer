using Cdax.Constellation.Renderer.Core;

namespace Cdax.Constellation.Renderer.Tests;

public class ProjectionViewTests
{
    [Fact]
    public void Camera2D_CentreIsInside_FarPointIsOutside()
    {
        var camera = new Camera2D();
        camera.CenterOn(10f, 20f);
        ProjectionView view = ProjectionView.ForCamera2D(camera, 800, 600);

        Assert.Equal(0, view.Outcode(10f, 20f, 0f));
        Assert.Equal(ProjectionView.OutRight, view.Outcode(10f + 1000f, 20f, 0f));
        Assert.Equal(ProjectionView.OutLeft, view.Outcode(10f - 1000f, 20f, 0f));
        Assert.NotEqual(0, view.Outcode(10f, 20f + 1000f, 0f) & ProjectionView.OutTop);
    }

    [Fact]
    public void Camera2D_ProjectionMatchesCameraWorldToScreen()
    {
        var camera = new Camera2D();
        camera.CenterOn(5f, -3f);
        camera.ZoomAt(100f, 100f, 800, 600, 2f);
        ProjectionView view = ProjectionView.ForCamera2D(camera, 800, 600);

        Assert.True(view.TryProject(12f, 7f, 0f, out float px, out float py));
        (float ex, float ey) = camera.WorldToScreen(12f, 7f, 800, 600);
        Assert.Equal(ex, px, 2);
        Assert.Equal(ey, py, 2);
    }

    [Fact]
    public void Camera3D_TargetIsInside_PointBehindEyeIsNearOutcoded()
    {
        var camera = new PerspectiveCamera3D(0f, 0f, 10f, 0f, 0f, 0f);
        ProjectionView view = ProjectionView.ForCamera3D(camera, 800, 600);

        Assert.Equal(0, view.Outcode(0f, 0f, 0f));
        Assert.Equal(ProjectionView.OutNear, view.Outcode(0f, 0f, 20f));
        Assert.False(view.TryProject(0f, 0f, 20f, out _, out _));
    }

    [Fact]
    public void Camera3D_ScreenYPointsDown()
    {
        var camera = new PerspectiveCamera3D(0f, 0f, 10f, 0f, 0f, 0f);
        ProjectionView view = ProjectionView.ForCamera3D(camera, 800, 600);

        Assert.True(view.TryProject(0f, 1f, 0f, out _, out float above));
        Assert.True(view.TryProject(0f, -1f, 0f, out _, out float below));
        Assert.True(above < below);
        Assert.True(view.TryProject(0f, 0f, 0f, out float cx, out float cy));
        Assert.Equal(400f, cx, 2);
        Assert.Equal(300f, cy, 2);
    }

    [Fact]
    public void NonFinitePoint_IsOutcodedAsOutsideEverything()
    {
        ProjectionView view = ProjectionView.ForCamera2D(new Camera2D(), 100, 100);
        Assert.Equal(ProjectionView.OutAll, view.Outcode(float.NaN, 0f, 0f));
        Assert.Equal(ProjectionView.OutAll, view.Outcode(0f, float.PositiveInfinity, 0f));
    }

    [Fact]
    public void SegmentPixels_2D_IsLengthTimesZoom()
    {
        var camera = new Camera2D();
        camera.ZoomAt(0f, 0f, 100, 100, 4f);
        ProjectionView view = ProjectionView.ForCamera2D(camera, 100, 100);
        Assert.Equal(4f * 5f, view.SegmentPixels(0f, 0f, 0f, 3f, 4f, 0f), 2);
    }

    [Fact]
    public void SegmentPixels_EndpointBehindEye_IsInfinite()
    {
        var camera = new PerspectiveCamera3D(0f, 0f, 10f, 0f, 0f, 0f);
        ProjectionView view = ProjectionView.ForCamera3D(camera, 800, 600);
        Assert.True(float.IsPositiveInfinity(view.SegmentPixels(0f, 0f, 0f, 0f, 0f, 50f)));
    }

    [Fact]
    public void Constructors_RejectBadSizes()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ProjectionView.ForCamera2D(new Camera2D(), 0, 10));
        Assert.Throws<ArgumentException>(() => ProjectionView.FromMatrix(new float[4], 10, 10));
    }
}
