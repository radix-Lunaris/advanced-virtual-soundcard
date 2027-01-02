using System.Windows;
using System.Windows.Media;
using Auralis.Core;

namespace Auralis.App;

public sealed partial class MainWindow
{
    // One drawing surface for up to 100 sends. Geometry is rebuilt only on resize.
    // The engine's foreground-only snapshots drive motion; no animation timer is retained.
    private sealed class RouteBranches(int inputs, string[] addresses) : FrameworkElement
    {
        private sealed class Branch(AudioRoute route, int row, int column, SignalNode source,
            SignalNode target, bool blocked, int channels)
        {
            public readonly AudioRoute Route = route;
            public readonly int Row = row, Column = column;
            public readonly bool Blocked = blocked;
            public readonly Brush Color = target.Accent;
            public bool Active, Visible = true;
            public float Level;
            public long HeldUntil;
            public double Start, End, Entry, Exit;
            public StreamGeometry? Curve;
            private readonly float _gain = MathF.Pow(10, route.GainDb / 20);
            public bool Matches(string id) => Route.InputId == id || Route.OutputId == id;

            // Estimate the upstream contribution from post-processing channel peaks.
            // The destination's mute/level belongs to its node, not this incoming edge.
            // Peaks cannot establish phase cancellation or an effect-return contribution.
            public float ReadLevel()
            {
                if (Blocked || source.Send is not { } peaks) return 0;
                float result = 0;
                for (int d = 0; d < channels; d++)
                {
                    float value = 0;
                    if (Route.ChannelMatrix is { } matrix)
                    {
                        for (int s = 0; s < Math.Min(channels, peaks.Count); s++)
                        {
                            int index = d * channels + s;
                            if (index < matrix.Count && float.IsFinite(peaks[s]))
                                value += Math.Max(0, peaks[s]) * Math.Abs(matrix[index]);
                        }
                    }
                    else
                    {
                        int index = Route.ChannelMap is { } map ? (d < map.Count ? map[d] : -1) : d;
                        if (index >= 0 && index < peaks.Count && float.IsFinite(peaks[index]))
                            value = Math.Max(0, peaks[index]);
                    }
                    result = Math.Max(result, value * _gain);
                }
                return float.IsFinite(result) ? result : 0;
            }
        }

        private readonly List<Branch> _edges = [];
        private readonly Dictionary<(Brush, double), Pen> _pens = [];
        private static readonly Brush Idle = Studio.ColorOf("#627083"), MutedLine = Studio.ColorOf("#FF868C");
        private string? _focus;
        private bool _live;
        private double _phase;
        private Size _geometrySize;
        public int Total => _edges.Count;

        public void SetLive(bool live) => _live = live;

        public void Add(AudioRoute route, int row, int column, SignalNode source, SignalNode target, bool blocked, int channels) =>
            _edges.Add(new(route, row, column, source, target, blocked, channels));

        public void Prepare()
        {
            foreach (var edge in _edges)
            {
                var from = _edges.Where(e => e.Row == edge.Row).OrderBy(e => e.Column).ToArray();
                var to = _edges.Where(e => e.Column == edge.Column).OrderBy(e => e.Row).ToArray();
                edge.Entry = Offset(from, edge);
                edge.Exit = Offset(to, edge);
            }
            static double Offset(Branch[] list, Branch e) =>
                (Array.IndexOf(list, e) - (list.Length - 1) / 2d) * Math.Min(8, 34d / list.Length);
        }

        public HashSet<string> FocusChannel(string? id)
        {
            _focus = id;
            HashSet<string> related = [];
            if (id != null) related.Add(id);
            foreach (var edge in _edges)
            {
                edge.Visible = id is null || edge.Matches(id);
                if (!edge.Visible || id is null) continue;
                related.Add(edge.Route.InputId);
                related.Add(edge.Route.OutputId);
            }
            InvalidateVisual();
            return related;
        }

        public string Describe(string id, MixerConfiguration config)
        {
            var input = config.Inputs.FirstOrDefault(i => i.Id == id);
            var parts = _edges.Where(e => e.Matches(id)).Select(e =>
                (input == null ? config.Inputs[e.Row].Name : addresses[e.Column]) + $"  {GainText(e.Route.GainDb)}");
            string ends = string.Join("   /   ", parts);
            if (ends.Length == 0) return "此通道尚未连接";
            return input == null ? config.Outputs.First(o => o.Id == id).Name + "  ←  " + ends : input.Name + "  →  " + ends;
        }

        public int Refresh(bool running)
        {
            int total = 0;
            bool changed = false, animate = false;
            long now = Environment.TickCount64;
            foreach (var edge in _edges)
            {
                float level = running ? edge.ReadLevel() : 0;
                if (!running) edge.HeldUntil = 0;
                else if (level >= SignalThreshold) edge.HeldUntil = now + 160;
                bool active = running && edge.HeldUntil > now;
                changed |= edge.Active != active || Math.Abs(edge.Level - level) > .002;
                edge.Level = level;
                edge.Active = active;
                if (active) { total++; animate |= edge.Visible; }
            }
            if (_live && SystemParameters.ClientAreaAnimation) _phase = now % 1750 / 1750d;
            if (changed || (_live && animate)) InvalidateVisual();
            return total;
        }

        private Pen Stroke(Brush brush, double width = 1.25)
        {
            if (_pens.TryGetValue((brush, width), out var pen)) return pen;
            pen = new Pen(brush, width);
            pen.Freeze();
            _pens.Add((brush, width), pen);
            return pen;
        }

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth, h = ActualHeight;
            if (w < 1 || h < 1 || inputs == 0 || addresses.Length == 0) return;
            if (RenderSize != _geometrySize)
            {
                _geometrySize = RenderSize;
                foreach (var edge in _edges)
                {
                    double a = edge.Start = h * (edge.Row + .5) / inputs + edge.Entry;
                    double b = edge.End = h * (edge.Column + .5) / addresses.Length + edge.Exit;
                    var path = new StreamGeometry();
                    using (var ctx = path.Open())
                    {
                        ctx.BeginFigure(new Point(0, a), false, false);
                        ctx.BezierTo(new Point(w * .44, a), new Point(w * .56, b), new Point(w, b), true, true);
                    }
                    path.Freeze();
                    edge.Curve = path;
                }
            }
            // Quiet paths first, then muted paths, then live paths so signal stays legible.
            for (int pass = 0; pass < 3; pass++)
            foreach (var e in _edges)
            {
                if (!e.Visible || (e.Active ? 2 : e.Blocked ? 1 : 0) != pass) continue;
                Brush line = e.Active ? e.Color : e.Blocked ? MutedLine : Idle;
                double pulse = SystemParameters.ClientAreaAnimation ? .8 + .2 * Math.Sin((_phase + e.Row * .13) * Math.PI * 2) : 1;
                double strength = e.Level > 0 ? Math.Clamp((20 * Math.Log10(e.Level) + 66) / 66, 0, 1) : 0;
                if (e.Active || e.Blocked)
                {
                    dc.PushOpacity(e.Blocked ? .12 : (.1 + .13 * strength) * pulse);
                    dc.DrawGeometry(null, Stroke(line, 7), e.Curve);
                    dc.Pop();
                }
                dc.PushOpacity(e.Active ? (.65 + .35 * strength) * pulse : e.Blocked ? .9 : _focus == null ? .5 : .8);
                dc.DrawGeometry(null, Stroke(line, e.Active ? 2.25 : e.Blocked ? 1.8 : 1.25), e.Curve);
                dc.DrawEllipse(line, null, new Point(2, e.Start), 2.6, 2.6);
                dc.DrawLine(Stroke(line), new Point(w - 9, e.End - 4), new Point(w - 2, e.End));
                dc.DrawLine(Stroke(line), new Point(w - 9, e.End + 4), new Point(w - 2, e.End));
                dc.Pop();
                if (!e.Active) continue;
                double t = SystemParameters.ClientAreaAnimation ? (_phase + e.Row * .17) % 1 : .5;
                double u = 1 - t, blend = t * t * (3 - 2 * t);
                var point = new Point(w * (1.32 * t * u * u + 1.68 * t * t * u + t * t * t),
                    e.Start + blend * (e.End - e.Start));
                dc.DrawEllipse(Studio.Ink, null, point, 2.8, 2.8);
            }
        }
    }
}
