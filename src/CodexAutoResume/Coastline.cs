using System.Windows;
using System.Windows.Media;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;

namespace CodexAutoResume;

/// <summary>A retained vector panorama. All artwork is local and scales with the window's DPI.</summary>
internal sealed class Coastline : FrameworkElement
{
    private bool _day;
    private bool _lit;

    internal bool Lit
    {
        set
        {
            if (_lit == value) return;
            _lit = value;
            _scene = null;
            InvalidateVisual();
        }
    }
    private DrawingGroup? _scene;
    private RadialGradientBrush? _shade;

    internal bool Day
    {
        set
        {
            if (_day == value) return;
            _day = value;
            _scene = null;
            _shade = null;
            InvalidateVisual();
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (ActualWidth <= 0 || ActualHeight <= 0) return;
        _scene ??= new Illustration(_day, _lit).Build();
        var scale = ActualHeight / 250;
        // Keep the lighthouse, moon and typography at natural proportions across aspect ratios.
        var offset = ActualWidth * .80 - 800 * scale;
        dc.PushClip(new RectangleGeometry(new Rect(RenderSize)));
        dc.PushTransform(new MatrixTransform(scale, 0, 0, scale, offset, 0));
        dc.DrawDrawing(_scene);
        dc.Pop();
        if (ActualWidth < 965)
        {
            // A separate, softly tapered scrim protects text when the panorama becomes narrower.
            if (_shade == null)
            {
                var veil = (Color)System.Windows.Media.ColorConverter.ConvertFromString(_day ? "#F2F7FE" : "#0E182B")!;
                Color With(byte alpha) => Color.FromArgb(alpha, veil.R, veil.G, veil.B);
                _shade = new RadialGradientBrush
                {
                    Center = new Point(.40, .49), GradientOrigin = new Point(.40, .49), RadiusX = .25, RadiusY = .315,
                    GradientStops = { new GradientStop(With(177), 0), new GradientStop(With(140), .52),
                        new GradientStop(With(0), 1) }
                };
                _shade.Freeze();
            }
            dc.PushOpacity(Math.Clamp((965 - ActualWidth) / 165, 0, 1));
            dc.DrawRectangle(_shade, null, new Rect(RenderSize));
            dc.Pop();
        }
        dc.Pop();
    }

    private sealed class Illustration(bool day, bool lit)
    {
        private readonly Random _random = new(377);
        private DrawingContext _g = null!;
        private static Color C(string hex) => (Color)System.Windows.Media.ColorConverter.ConvertFromString("#" + hex)!;
        private Color Tone(string night, string sunrise) => C(day ? sunrise : night);
        private static SolidColorBrush Ink(Color color) => new(color);
        private static Color Alpha(Color c, byte a) => Color.FromArgb(a, c.R, c.G, c.B);
        private static LinearGradientBrush Fade(double x1, double y1, double x2, double y2,
            params (double At, Color Value)[] stops)
        {
            var brush = new LinearGradientBrush { StartPoint = new Point(x1, y1), EndPoint = new Point(x2, y2),
                MappingMode = BrushMappingMode.Absolute };
            foreach (var (at, color) in stops) brush.GradientStops.Add(new GradientStop(color, at));
            return brush;
        }

        private void Shape(Brush fill, string d) => _g.DrawGeometry(fill, null, Geometry.Parse(d));
        private void Spot(double x, double y, double rx, double ry, Color fill) =>
            _g.DrawEllipse(Ink(fill), null, new Point(x, y), rx, ry);
        private void Glow(double x, double y, double rx, double ry, Color color)
        {
            var light = new RadialGradientBrush(color, Alpha(color, 0));
            light.GradientStops.Add(new GradientStop(Alpha(color, (byte)(color.A * .42)), .45));
            _g.DrawEllipse(light, null, new Point(x, y), rx, ry);
        }

        private void Line(double x, double y, double u, double v, Color color, double width = 1) =>
            _g.DrawLine(new Pen(Ink(color), width) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round },
                new Point(x, y), new Point(u, v));

        private void Fill(Color c, params Point[] points)
        {
            var path = new StreamGeometry();
            using (var part = path.Open())
            {
                part.BeginFigure(points[0], true, true);
                for (int i = 1; i < points.Length; i++) part.LineTo(points[i], true, false);
            }
            _g.DrawGeometry(Ink(c), null, path);
        }

        internal DrawingGroup Build()
        {
            var scene = new DrawingGroup();
            using (_g = scene.Open())
            {
                Sky();
                Headlands();
                Sea();
                Lighthouse();
                Cliff();
                var baseColor = Tone("0C121F", "F3F7FC");
                var veil = Tone("0E182B", "F2F7FE");
                _g.DrawRectangle(Fade(135, 0, 636, 0, (0, veil), (.35, Alpha(veil, 253)),
                    (.61, Alpha(veil, 191)), (.86, Alpha(veil, 30)), (1, Alpha(veil, 0))),
                    null, new Rect(-4000, 0, 8000, 250));
                _g.DrawRectangle(Fade(0, 185, 0, 250, (0, Alpha(baseColor, 0)),
                    (.56, Alpha(baseColor, 155)), (1, baseColor)), null, new Rect(-4000, 0, 8000, 250));
            }
            scene.Freeze();
            return scene;
        }

        private void Sky()
        {
            var sky = Fade(0, 0, 0, 159, (0, Tone("10192F", "DFEDFF")), (.36, Tone("1C3660", "B6D8F7")),
                (.68, Tone("356794", "FAD5BB")), (.88, Tone("678FAC", "FFE0B1")), (1, Tone("FCB9A0", "FFBC89")));
            _g.DrawRectangle(sky, null, new Rect(-4000, 0, 8000, 250));
            Glow(682, 140, 315, 112, Tone("8B78E1E3", "BAFFF0BD"));
            Glow(456, 129, 230, 122, Tone("756171D1", "8AC4DFFF"));
            if (!day)
            {
                var star = C("D4F1FF");
                for (var i = 0; i < 165; i++)
                {
                    var x = _random.Next(290, 1210);
                    var y = _random.Next(3, 136);
                    var r = .18 + Math.Pow(_random.NextDouble(), 3) * .88;
                    Spot(x, y, r, r, Alpha(star, (byte)_random.Next(58, y < 47 && x > 675 ? 124 : 245)));
                }
                foreach (var p in new Point[] { new(535, 54), new(732, 58), new(948, 75), new(441, 85), new(607, 103) })
                {
                    Glow(p.X, p.Y, 7, 7, C("8E65DBFA"));
                    Spot(p.X, p.Y, .7, 2.8, star);
                    Spot(p.X, p.Y, 2.4, .6, star);
                }
                Shape(Fade(561, 74, 613, 42, (0, C("F9E2FDFB")), (1, C("00D8FFFF"))),
                    "M561,74 L613,42 563,74 Z");
                Spot(562, 73.5, 1.3, 1.3, star);
            }
            var disc = Tone("E5FAFF", "FFF7D9");
            Glow(676, 88, 97, 93, Tone("737AE1F9", "DAFFF1BA"));
            Glow(676, 88, 43, 43, Alpha(disc, 135));
            Spot(676, 88, 21, 21, disc);
            Spot(676, 88, 23.8, 23.8, Alpha(disc, 47));
            var cloud = Tone("B0D5F2", "FFFFFF");
            Shape(Ink(Alpha(cloud, 86)), "M501,99 Q526,95 545,97 Q560,92 579,97 L608,99 Z M635,108 Q653,105 669,106 Q678,101 705,106 L743,108 Z");
            Shape(Ink(Alpha(cloud, 58)), "M832,87 Q871,84 897,85 Q919,80 937,85 L991,87 Z M535,115 L551,113 564,113 574,111 603,115 Z");
            for (var i = 0; i < 19; i++)
            {
                int x = _random.Next(470, 1020), y = _random.Next(81, 145);
                Spot(x, y, _random.Next(7, 31), .32, Alpha(cloud, 56));
            }
            if (day)
            {
                var wing = Ink(C("94535C77"));
                Shape(wing, "M532,78 Q538,77 541,81 Q546,76 552,76 Q545,78 541,83 Q537,79 532,78 Z M560,66 Q564,65 568,69 Q571,65 576,65 L568,71 Z M579,80 Q583,78 586,82 Q589,78 594,79 L586,84 Z");
            }
        }

        private void Headlands()
        {
            Shape(Ink(Tone("6A80A1", "DB9894")), "M-500,155 L-500,84 403,68 471,100 490,99 509,108 518,106 560,125 583,129 603,126 640,140 654,142 698,156 Z");
            Shape(Ink(Tone("55799B", "CE94A3")), "M657,158 L704,149 730,136 741,138 761,130 772,132 818,106 872,114 933,90 973,106 1070,77 1800,42 1800,163 Z");
            Shape(Ink(Tone("314F79", "8A84A2")), "M-500,158 L-500,64 413,82 473,112 491,118 505,117 549,138 565,139 586,145 620,150 633,155 Z");
            Shape(Ink(Tone("2C5271", "7D88A1")), "M687,159 L737,150 766,143 795,125 871,122 909,116 951,101 975,95 1015,78 1068,90 2300,32 2300,161 Z");
            Shape(Ink(Tone("203C5C", "5D708A")), "M-500,158 L-500,54 363,85 421,98 457,115 502,144 526,151 552,154 562,158 Z");
            Glow(664, 150, 149, 20, Tone("664DCCDC", "8CFFDB98"));
        }

        private void Sea()
        {
            var water = Fade(0, 156, 0, 238, (0, Tone("4498AB", "9EC7CC")), (.40, Tone("265E7C", "6FA7BC")),
                (1, Tone("142844", "50839E")));
            _g.DrawRectangle(water, null, new Rect(-4000, 156, 8000, 100));
            Glow(676, 162, 75, 68, Tone("66B5F9F0", "99FFF1CA"));
            for (int i = 0; i < 134; i++)
            {
                var y = _random.Next(157, 224);
                var x = _random.Next(415, 815);
                Spot(x, y, _random.Next(3, 20), .26 + _random.NextDouble() * .45, Alpha(Tone("9DCDE0","FFFAE0"), (byte)_random.Next(14, 100)));
            }
            for (int i = 0; i < 64; i++)
            {
                var y = _random.Next(157, 214);
                var x = 676 + (_random.NextDouble() - .5) * (y - 106) * .63;
                Spot(x, y, _random.Next(2, 13), .3 + _random.NextDouble() * .48, Alpha(Tone("C8FFF4","FFF1C4"), (byte)_random.Next(42, 210)));
            }
            var rocks = Ink(Tone("1A3752", "436884"));
            Shape(rocks, "M480,171 L495,158 513,162 525,169 543,170 557,177 491,178 Z M584,182 L594,178 599,179 605,182 Z M620,171 L626,168 635,171 Z");
        }

        private void Lighthouse()
        {
            var dark = Tone("11263C", "354866");
            var wall = Tone("ABD6DC", "FFEBC8");
            var shade = Tone("558098", "B97E75");
            var roof = Tone("CA695C", "CB5540");
            var lamp = Tone("FFF5BE", "FFE483");
            // Light falls toward the open sea. The nearer edges are deliberately brighter.
            if (lit)
                Shape(Fade(531, 131, 805, 73, (0, Alpha(lamp, 0)), (.58, Alpha(lamp, day ? (byte)24 : (byte)40)),
                    (1, Alpha(lamp, day ? (byte)99 : (byte)174))), "M806,70 L467,105 467,178 806,76 Z");
            Shape(Ink(dark), "M786,151 L795,77 818,77 827,151 Z");
            Shape(Ink(wall), "M789,149 L797,82 815,82 823,149 Z");
            Shape(Ink(shade), "M811,82 L815,82 823,149 812,149 Z");
            Shape(Ink(roof), "M793.6,110 L795.2,96 Q806,98 816.8,96 L818.5,110 Q806,112 793.6,110 Z");
            Shape(Ink(Alpha(dark, 87)), "M811,96 L816.8,96 818.5,110 811.5,111 Z");
            Shape(Ink(dark), "M792,82 L789,78 823,78 820,82 Z M797,78 L797,66 815,66 815,78 Z M793,66 L806,57 819,66 Z");
            Line(806, 57, 806, 50, dark, 1.4);
            Spot(806, 50, 1.6, 1.6, roof);
            Shape(Ink(lit ? lamp : shade), "M799,68 H813 V77 H799 Z");
            foreach (int x in new[] { 789, 794, 800, 806, 812, 818, 823 }) Line(x, 74, x, 79, dark, .8);
            Line(789, 74, 823, 74, dark, .8);
            Line(803, 67, 803, 78, dark, .9);
            Line(809, 67, 809, 78, dark, .9);
            foreach (int y in new[] { 87, 101, 117, 130 })
            {
                Line(803, y, 803, y + 4, dark, 3);
                if (y != 101) Line(802.8, y, 802.8, y + 3, lamp, 1.6);
            }
            if (lit)
            {
                Glow(805, 73, 37, 30, Alpha(lamp, day ? (byte)56 : (byte)112));
                Glow(805, 73, 17, 13, Alpha(lamp, 167));
                Spot(805, 73, 3.2, 3.2, C("FFFFEC"));
            }

            // Keeper's cottage and nearby lanterns.
            Shape(Ink(shade), "M820,153 V133 L831,123 H850 L861,133 V153 Z");
            Shape(Ink(wall), "M820,153 V133 L831,123 841,133 V153 Z");
            Shape(Ink(roof), "M817,134 L830,121 H852 L864,134 H840 L830,124 820,134 Z");
            Shape(Ink(dark), "M848,125 V119 H852 V128 Z M828,151 V139 H833 V151 Z");
            foreach (var x in new[] {824, 837, 845, 853})
            {
                Glow(x, 140, 7, 7, Alpha(lamp, 135));
                Line(x, 138, x, 141, lamp, 2.8);
            }
            for (var i = 0; i < 7; i++)
            {
                var x = 759 + i * 6;
                Line(x, 143 - i, x, 150 - i, dark, 1);
            }
            Line(759, 145, 795, 139, dark, .9);
        }

        private void Pine(double x, double y, double h, Color color)
        {
            Line(x, y, x, y - h * .8, color, h * .047);
            for (int i = 0; i < 4; i++)
            {
                var center = y - h * (.98 - .16 * i);
                var span = h * (.08 + .037 * i);
                var b = center + h * (.32 + i * .027);
                Fill(color, new(x, center), new(x - span, b), new(x + .3, b - 1.4), new(x + span * .86, b - .2));
            }
        }

        private void Cliff()
        {
            var ink = Tone("102339", "34576B");
            var mist = Tone("1B3654", "567D86");
            var front = Tone("09192C", "21435B");
            for (int i = 0; i < 52; i++)
            {
                double x = 858 + i * 4.2;
                Pine(x, 154 - (x - 858) * .29, _random.Next(6, 29), mist);
            }
            Shape(Ink(ink), "M684,209 L713,180 725,179 736,167 743,165 752,153 781,144 791,143 806,141 832,146 861,143 902,127 918,129 957,111 975,111 1030,84 1107,56 1660,80 1800,250 684,250 Z");
            Shape(Ink(mist), "M714,180 L734,174 753,153 785,144 810,142 782,150 773,159 758,162 737,183 718,188 Z");
            Shape(Ink(Tone("31546A", "839698")), "M731,171 L747,159 752,152 791,142 807,142 772,148 753,157 742,170 Z M707,186 L713,179 737,175 724,180 Z");
            for (int i = 0; i < 26; i++)
            {
                var x = 854 + i * 8;
                Pine(x, 158 - (x - 854) * .31, _random.Next(12, 41), ink);
            }
            Shape(Ink(front), "M685,222 L748,196 773,179 792,176 812,170 838,163 868,160 886,153 907,153 936,137 962,131 1010,122 1114,81 1855,90 1855,250 685,250 Z");
            for (int i = 0; i < 23; i++)
            {
                var x = 855 + i * 11;
                Pine(x, 181 - (x - 855) * .30, _random.Next(19, 54), front);
            }
            for (int i = 0; i < 15; i++)
                Pine(396 + i * 9, 186 - (i < 6 ? 18 : 0), _random.Next(12, 53), ink);
            Shape(Ink(front), "M-400,184 L416,155 450,166 495,176 527,189 560,193 580,206 645,218 645,250 -400,250 Z");
        }
    }
}
