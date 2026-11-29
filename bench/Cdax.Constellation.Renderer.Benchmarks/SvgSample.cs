using System.Globalization;
using System.Text;
using Cdax.Constellation.Renderer.Core;

namespace Cdax.Constellation.Renderer.Benchmarks;

/// <summary>
/// Draws what the planner emitted as an SVG, so the README pictures are the real output of the real code: the same
/// culling, fading and decimation that feed the GPU buffers.
/// </summary>
internal static class SvgSample
{
    public static void Write(string path, SyntheticGraph graph, ProjectionView view, PointLinePlanner planner, string caption)
    {
        int w = view.WidthPixels;
        int h = view.HeightPixels;
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 {w} {h}\" width=\"{w}\" height=\"{h}\" role=\"img\" aria-label=\"{caption}\">\n");
        sb.Append(CultureInfo.InvariantCulture, $"<rect width=\"{w}\" height=\"{h}\" fill=\"#070b1a\"/>\n");
        sb.Append("<g stroke=\"#7aa2ff\" stroke-width=\"0.6\" stroke-linecap=\"round\" fill=\"none\">\n");
        ReadOnlySpan<float> e = planner.Edges.Floats;
        for (int i = 0; i < planner.Edges.InstanceCount; i++)
        {
            int o = i * EdgeInstanceBuffer.FloatsPerInstance;
            if (view.TryProject(e[o], e[o + 1], e[o + 2], out float ax, out float ay) &&
                view.TryProject(e[o + 3], e[o + 4], e[o + 5], out float bx, out float by))
            {
                float opacity = 0.10f + (0.35f * e[o + 6]);
                sb.Append(CultureInfo.InvariantCulture, $"<path d=\"M{ax:0.#} {ay:0.#}L{bx:0.#} {by:0.#}\" stroke-opacity=\"{opacity:0.##}\"/>\n");
            }
        }

        sb.Append("</g>\n<g fill=\"#e8f0ff\">\n");
        ReadOnlySpan<float> p = planner.Points.Floats;
        for (int i = 0; i < planner.Points.InstanceCount; i++)
        {
            int o = i * PointInstanceBuffer.FloatsPerInstance;
            if (view.TryProject(p[o], p[o + 1], p[o + 2], out float px, out float py))
            {
                sb.Append(CultureInfo.InvariantCulture, $"<circle cx=\"{px:0.#}\" cy=\"{py:0.#}\" r=\"1.1\"/>\n");
            }
        }

        sb.Append("</g>\n</svg>\n");
        File.WriteAllText(path, sb.ToString());
    }
}
