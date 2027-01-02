using System.Windows;
using System.Windows.Media;

namespace Auralis.App.Controls;

/// <summary>Compact peak meter with separate, dB-proportional green/amber/red ranges.</summary>
public sealed class SignalLevelMeter : FrameworkElement
{
    private double _db = -60;
    private static readonly double[] Limits = [-60, -9, -3, 0];
    private static readonly Brush[] Lit = [Studio.Mint, Studio.Amber, Studio.ColorOf("#FF868C")];
    private static readonly Brush[] Dim = [Studio.ColorOf("#294741"), Studio.ColorOf("#4B3D2F"), Studio.ColorOf("#4D3039")];

    public SignalLevelMeter()
    {
        Height = 5;
        SnapsToDevicePixels = true;
        ToolTip = "−60～0 dBFS · 绿色低于 −9 · 橙色 −9～−3 · 红色 −3～0";
    }

    public void Update(float level)
    {
        double db = float.IsFinite(level) && level > 0 ? Math.Clamp(20 * Math.Log10(level), -60, 0) : -60;
        db = Math.Round(db, 1);
        if (db == _db) return;
        _db = db;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (ActualWidth <= 0 || ActualHeight <= 0) return;
        for (int i = 0; i < Lit.Length; i++)
        {
            double x = (Limits[i] + 60) / 60 * ActualWidth;
            double end = (Limits[i + 1] + 60) / 60 * ActualWidth;
            double gap = i == Lit.Length - 1 ? 0 : Math.Min(2, (end - x) / 4);
            double width = Math.Max(0, end - x - gap);
            dc.DrawRoundedRectangle(Dim[i], null, new Rect(x, 0, width, ActualHeight), 1, 1);
            double amount = Math.Clamp((_db - Limits[i]) / (Limits[i + 1] - Limits[i]), 0, 1);
            if (amount > 0) dc.DrawRoundedRectangle(Lit[i], null, new Rect(x, 0, width * amount, ActualHeight), 1, 1);
        }
    }
}
