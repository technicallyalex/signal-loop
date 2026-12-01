using System;
using System.Windows;
using System.Windows.Media;

namespace SignalLoopUi
{
    public sealed class ControlFrame : FrameworkElement
    {
        public static readonly DependencyProperty OutlineProperty =
            DependencyProperty.Register("Outline", typeof(Brush), typeof(ControlFrame), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty FillProperty =
            DependencyProperty.Register("Fill", typeof(Brush), typeof(ControlFrame), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty WeightProperty =
            DependencyProperty.Register("Weight", typeof(double), typeof(ControlFrame), new FrameworkPropertyMetadata(1.0, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty RadiusProperty =
            DependencyProperty.Register("Radius", typeof(double), typeof(ControlFrame), new FrameworkPropertyMetadata(2.0, FrameworkPropertyMetadataOptions.AffectsRender));

        public Brush Outline { get { return (Brush)GetValue(OutlineProperty); } set { SetValue(OutlineProperty, value); } }
        public Brush Fill { get { return (Brush)GetValue(FillProperty); } set { SetValue(FillProperty, value); } }
        public double Weight { get { return (double)GetValue(WeightProperty); } set { SetValue(WeightProperty, value); } }
        public double Radius { get { return (double)GetValue(RadiusProperty); } set { SetValue(RadiusProperty, value); } }

        protected override void OnRender(DrawingContext drawing)
        {
            double width = RenderSize.Width, height = RenderSize.Height;
            if (width <= 0 || height <= 0) return;
            var dpi = VisualTreeHelper.GetDpi(this);
            double insetX = Math.Ceiling(Weight * dpi.DpiScaleX) / dpi.DpiScaleX;
            double insetY = Math.Ceiling(Weight * dpi.DpiScaleY) / dpi.DpiScaleY;
            drawing.DrawRoundedRectangle(Outline, null, new Rect(0, 0, width, height), Radius, Radius);
            if (width <= insetX * 2 || height <= insetY * 2) return;
            drawing.DrawRoundedRectangle(Fill, null,
                new Rect(insetX, insetY, width - insetX * 2, height - insetY * 2),
                Math.Max(0, Radius - insetX), Math.Max(0, Radius - insetY));
        }
    }
}
