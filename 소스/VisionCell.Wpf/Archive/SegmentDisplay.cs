using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Media;

namespace VisionCell.Wpf.Archive;

public sealed class SegmentDisplay : FrameworkElement
{
    private sealed class DisplayPeer(SegmentDisplay owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override string GetNameCore()
        {
            return (base.GetNameCore() + " " + owner.Text).Trim();
        }

        protected override AutomationControlType GetAutomationControlTypeCore()
        {
            return AutomationControlType.Text;
        }
    }

    public static readonly DependencyProperty TextProperty = DependencyProperty.Register("Text", typeof(string), typeof(SegmentDisplay), new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty LightFaceProperty = DependencyProperty.Register("LightFace", typeof(bool), typeof(SegmentDisplay), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty DisplayInkProperty = DependencyProperty.Register("DisplayInk", typeof(Brush), typeof(SegmentDisplay), new FrameworkPropertyMetadata(Brushes.DarkGoldenrod, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly int[] Digits = new int[10] { 63, 6, 91, 79, 102, 109, 125, 7, 127, 111 };

    private static readonly Geometry[] Segments = new string[7] { "M2.6,1 L4.4,0 15,0 16.3,1.4 14.2,3.3 4.4,3.3 Z", "M16.9,1.9 L18.1,3.4 17,12.4 15.2,14 13.9,12.4 14.9,4 Z", "M15.1,15.4 L16.6,17 15.5,26 13.8,27.6 12.5,25.7 13.4,17.1 Z", "M2,27.9 L3.4,26.1 11.7,26.1 13.2,28 11.9,29.4 3.5,29.4 Z", "M.6,16.8 L2.3,15.2 3.7,17 2.8,25.4 1.4,27.2 0,25.7 Z", "M2.2,2.1 L4,4.1 3.1,12.1 1.6,13.8 .3,12.2 1.1,3.5 Z", "M2.4,14.6 L4.2,13.1 13.1,13.1 14.5,14.6 12.7,16.2 3.9,16.2 Z" }.Select((string path) =>
    {
        Geometry geometry = Geometry.Parse(path);
        geometry.Freeze();
        return geometry;
    }).ToArray();

    private static readonly Geometry Comma = Geometry.Parse("M1,25 H4 V28 L1,32 H0 L1.5,28 H.5 Z");

    private static readonly Brush Amber = new SolidColorBrush(Color.FromRgb(byte.MaxValue, 181, 38));

    private static readonly Brush Unlit = new SolidColorBrush(Color.FromRgb(37, 31, 22));

    private static readonly Brush Glass = new SolidColorBrush(Color.FromRgb(19, 19, 17));

    private static readonly Pen Rim = new Pen(new SolidColorBrush(Color.FromRgb(69, 68, 65)), 1.0);

    public string Text
    {
        get
        {
            return (string)GetValue(TextProperty);
        }
        set
        {
            SetValue(TextProperty, value);
        }
    }

    public bool LightFace
    {
        get
        {
            return (bool)GetValue(LightFaceProperty);
        }
        set
        {
            SetValue(LightFaceProperty, value);
        }
    }

    public Brush DisplayInk
    {
        get
        {
            return (Brush)GetValue(DisplayInkProperty);
        }
        set
        {
            SetValue(DisplayInkProperty, value);
        }
    }

    private static int Advance(char ch)
    {
        switch (ch)
        {
        case ',':
        case ':':
            return 7;
        case ' ':
            return 8;
        case '-':
            return 14;
        default:
            return 22;
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (ActualWidth < 4.0 || ActualHeight < 4.0)
        {
            return;
        }
        if (!LightFace)
        {
            dc.DrawRoundedRectangle(Glass, Rim, new Rect(0.5, 0.5, ActualWidth - 1.0, ActualHeight - 1.0), 3.0, 3.0);
        }
        Brush brush = (LightFace ? DisplayInk : Amber);
        string text = string.Join(" ", (Text ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (text.Length == 0)
        {
            return;
        }
        double num = ((IEnumerable<char>)text).Sum((Func<char, int>)Advance) - 2;
        double num2 = (LightFace ? 1 : 10);
        double num3 = Math.Min(Math.Max(1.0, ActualWidth - num2) / num, Math.Max(1.0, ActualHeight - num2) / 32.0);
        dc.PushTransform(new TranslateTransform((ActualWidth - num * num3) / 2.0, (ActualHeight - 31.0 * num3) / 2.0));
        dc.PushTransform(new ScaleTransform(num3, num3));
        double num4 = 0.0;
        string text2 = text;
        foreach (char c in text2)
        {
            dc.PushTransform(new TranslateTransform(num4, 0.0));
            if (c >= '0' && c <= '9')
            {
                int num5 = Digits[c - 48];
                for (int j = 0; j < Segments.Length; j++)
                {
                    DrawingContext drawingContext = dc;
                    Brush brush2;
                    if ((num5 & (1 << j)) != 0)
                    {
                        brush2 = brush;
                    }
                    else
                    {
                        brush2 = (LightFace ? Brushes.Transparent : Unlit);
                    }
                    drawingContext.DrawGeometry(brush2, null, Segments[j]);
                }
            }
            else
            {
                switch (c)
                {
                case ':':
                    dc.DrawRectangle(brush, null, new Rect(1.5, 8.0, 3.0, 3.0));
                    dc.DrawRectangle(brush, null, new Rect(0.4, 21.0, 3.0, 3.0));
                    break;
                case ',':
                    dc.DrawGeometry(Amber, null, Comma);
                    break;
                case '-':
                    dc.DrawRectangle(Amber, null, new Rect(1.0, 13.8, 9.5, 2.7));
                    break;
                }
            }
            dc.Pop();
            num4 += (double)Advance(c);
        }
        dc.Pop();
        dc.Pop();
    }

    protected override AutomationPeer OnCreateAutomationPeer()
    {
        return new DisplayPeer(this);
    }
}
