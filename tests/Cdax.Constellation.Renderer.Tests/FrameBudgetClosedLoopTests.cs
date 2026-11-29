using Cdax.Constellation.Renderer.Core;
using Xunit;

namespace Cdax.Constellation.Renderer.Tests;

/// <summary>
/// Closed-loop checks of <see cref="FrameBudgetController"/> against a simulated renderer on a fake clock: frame time is
/// computed from the budgets the controller hands out, so no wall time or GPU is involved and every run is identical.
/// </summary>
public sealed class FrameBudgetClosedLoopTests
{
    private const double _target = 16.0;

    /// <summary>One simulated frame: a fixed cost, a cost per line and per node instance, and a small deterministic wobble.</summary>
    private sealed class FakeRenderer(double fixedMs, double msPerMillionLines, double msPerMillionInstances, int seed)
    {
        private readonly Random _rng = new(seed);

        public double Load { get; set; } = 1.0;

        public double Frame(FrameBudgetController controller)
        {
            double lines = controller.EdgeBudget / 1_000_000.0;
            double instances = controller.Current().MaxInstances / 1_000_000.0;
            double wobble = 1.0 + ((_rng.NextDouble() - 0.5) * 0.2);
            return (fixedMs + (Load * ((lines * msPerMillionLines) + (instances * msPerMillionInstances)))) * wobble;
        }
    }

    private static (List<double> Times, List<float> Details) Run(FakeRenderer renderer, FrameBudgetController controller, int frames, Action<int>? atFrame = null)
    {
        var times = new List<double>(frames);
        var details = new List<float>(frames);
        for (int i = 0; i < frames; i++)
        {
            atFrame?.Invoke(i);
            double ms = renderer.Frame(controller);
            controller.Update(ms);
            times.Add(ms);
            details.Add(controller.Detail);
        }

        return (times, details);
    }

    private static double P95(IEnumerable<double> values)
    {
        double[] sorted = [.. values.Order()];
        return sorted[(int)Math.Ceiling(sorted.Length * 0.95) - 1];
    }

    private static int DirectionChanges(List<float> details, int from)
    {
        int changes = 0;
        int last = 0;
        for (int i = from + 1; i < details.Count; i++)
        {
            int direction = Math.Sign(details[i] - details[i - 1]);
            if (direction != 0)
            {
                if (last != 0 && direction != last)
                {
                    changes++;
                }

                last = direction;
            }
        }

        return changes;
    }

    [Fact]
    public void Overloaded_Renderer_SettlesUnderTargetAtP95()
    {
        // Costs 2 ms fixed, 30 ms per million lines and 6 ms per million instances: the Mid tier alone is about 28 ms.
        var renderer = new FakeRenderer(2.0, 30.0, 6.0, seed: 1);
        var controller = new FrameBudgetController(RenderTiers.Mid, _target);
        (List<double> times, List<float> details) = Run(renderer, controller, 900);

        Assert.True(times[0] > _target, "the scenario must start over target");
        Assert.True(P95(times.Skip(600)) <= _target * 1.02, $"p95 {P95(times.Skip(600)):F2} ms after settling");
        Assert.True(details[^1] < 1f, "detail was lowered to hold the target");
        Assert.True(details[^1] >= FrameBudgetController.MinDetail);
    }

    [Fact]
    public void Settled_Controller_DoesNotOscillate()
    {
        var renderer = new FakeRenderer(2.0, 30.0, 6.0, seed: 2);
        var controller = new FrameBudgetController(RenderTiers.Mid, _target);
        (_, List<float> details) = Run(renderer, controller, 1500);

        // After settling, detail may creep up a step now and then, and drop when that overshoots, but must not chatter.
        int changes = DirectionChanges(details, from: 700);
        Assert.True(changes <= 12, $"{changes} direction changes in 800 frames");
        float min = details.Skip(700).Min();
        float max = details.Skip(700).Max();
        Assert.True(max / min < 1.6f, $"detail wandered between {min:F3} and {max:F3}");
    }

    [Fact]
    public void LightScene_SpendsHeadroomOnQuality_ThenStops()
    {
        var renderer = new FakeRenderer(1.0, 4.0, 1.0, seed: 3);
        var controller = new FrameBudgetController(RenderTiers.Mid, _target);
        (List<double> times, List<float> details) = Run(renderer, controller, 1200);

        Assert.Equal(FrameBudgetController.MaxDetail, details[^1]);
        Assert.True(P95(times) < _target);
    }

    [Fact]
    public void LoadStep_IsAbsorbedWithinAFewDozenFrames()
    {
        var renderer = new FakeRenderer(2.0, 12.0, 3.0, seed: 4);
        var controller = new FrameBudgetController(RenderTiers.Mid, _target);
        (List<double> times, List<float> details) = Run(renderer, controller, 1000, i =>
        {
            if (i == 400)
            {
                renderer.Load = 3.0; // the camera moves onto a dense region
            }
        });

        double before = details[399];
        Assert.True(P95(times.Skip(200).Take(200)) <= _target * 1.05);
        Assert.True(details[430] < before, "detail drops soon after the load step");
        Assert.True(P95(times.Skip(700)) <= _target * 1.05, $"p95 {P95(times.Skip(700)):F2} ms after the step");
    }

    [Fact]
    public void EdgeBudget_FollowsDetail()
    {
        var controller = new FrameBudgetController(RenderTiers.Mid, _target);
        int start = controller.EdgeBudget;
        for (int i = 0; i < 20; i++)
        {
            controller.Update(_target * 2);
        }

        Assert.True(controller.EdgeBudget < start / 4);
        Assert.True(controller.EdgeBudget >= 0);
    }
}
