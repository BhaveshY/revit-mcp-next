using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using DB = Autodesk.Revit.DB;
using Room = Autodesk.Revit.DB.Architecture.Room;

namespace RevitMcpNext.Addin
{
    /// <summary>
    /// capture overlay= (coords, ids, rooms): drawn on the finished image in memory with WPF, never in the model. Needs
    /// bounds (cropped plans; sheets for coords) to map model mm onto pixels: x_px = (x - x0) / mm_per_px,
    /// y_px = (y1 - y) / mm_per_px.
    /// coords: a labelled grid at a round mm step so a vision model can read [x,y] off the image.
    /// ids: pill badges (W:304601, D:..., Win:...) at element anchors, nudged apart; listed in data.overlay_labels.
    /// rooms: "Name #Number (Area m²)" at each placed room's centre.
    /// </summary>
    internal static class CaptureOverlay
    {
        public const string Coords = "coords";
        public const string Ids = "ids";
        public const string Rooms = "rooms";
        public static readonly string[] All = { Coords, Ids, Rooms };

        private const int MaxBadges = 40;
        private static readonly double[] Steps = { 500, 1000, 2000, 5000, 10000, 20000, 50000, 100000, 200000, 500000 };

        /// <summary>One element label: tag (W:304601), category, model point (mm), colour.</summary>
        internal sealed class Label
        {
            public string Tag;
            public long Id;
            public string Category;
            public double X;
            public double Y;
            public Color Color;
            public bool IsRoom;
            public string Text;
        }

        private sealed class Kind
        {
            public DB.BuiltInCategory Category;
            public string Prefix;
            public int Cap;
            public Color Color;
        }

        private static readonly Kind[] Kinds =
        {
            new Kind { Category = DB.BuiltInCategory.OST_Walls, Prefix = "W", Cap = 14, Color = Color.FromRgb(55, 71, 79) },
            new Kind { Category = DB.BuiltInCategory.OST_Doors, Prefix = "D", Cap = 10, Color = Color.FromRgb(230, 81, 0) },
            new Kind { Category = DB.BuiltInCategory.OST_Windows, Prefix = "Win", Cap = 10, Color = Color.FromRgb(0, 131, 143) },
            new Kind { Category = DB.BuiltInCategory.OST_StructuralColumns, Prefix = "C", Cap = 8, Color = Color.FromRgb(94, 53, 177) },
            new Kind { Category = DB.BuiltInCategory.OST_Columns, Prefix = "C", Cap = 8, Color = Color.FromRgb(94, 53, 177) },
            new Kind { Category = DB.BuiltInCategory.OST_Furniture, Prefix = "F", Cap = 8, Color = Color.FromRgb(46, 125, 50) },
            new Kind { Category = DB.BuiltInCategory.OST_FurnitureSystems, Prefix = "F", Cap = 4, Color = Color.FromRgb(46, 125, 50) },
            new Kind { Category = DB.BuiltInCategory.OST_SpecialityEquipment, Prefix = "E", Cap = 4, Color = Color.FromRgb(109, 76, 65) },
            new Kind { Category = DB.BuiltInCategory.OST_MechanicalEquipment, Prefix = "E", Cap = 4, Color = Color.FromRgb(109, 76, 65) },
            new Kind { Category = DB.BuiltInCategory.OST_PlumbingFixtures, Prefix = "P", Cap = 4, Color = Color.FromRgb(21, 101, 192) },
            new Kind { Category = DB.BuiltInCategory.OST_Rooms, Prefix = "R", Cap = 10, Color = Color.FromRgb(198, 40, 40) },
        };

        /// <summary>overlay values → canonical names (synonyms and 'all' for in-process callers).</summary>
        public static List<string> Parse(IEnumerable<string> values)
        {
            var result = new List<string>();
            foreach (string raw in values ?? Enumerable.Empty<string>())
            {
                string v = (raw ?? string.Empty).Trim().ToLowerInvariant();
                string canonical;
                switch (v)
                {
                    case "all": result.AddRange(All); continue;
                    case "coords": case "grid": case "coordinates": case "ruler": canonical = Coords; break;
                    case "ids": case "labels": case "elements": canonical = Ids; break;
                    case "rooms": case "room": canonical = Rooms; break;
                    default: throw OpException.InvalidArgs("overlay", "'" + raw + "' is not one of coords, ids, rooms (or all)");
                }
                result.Add(canonical);
            }
            return result.Distinct().OrderBy(v => Array.IndexOf(All, v)).ToList();
        }

        /// <summary>Visible elements (ids) and placed rooms (rooms) of a plan view inside the bounds, in mm.</summary>
        public static List<Label> Collect(DB.Document doc, DB.View view, double[] boundsMm, bool ids, bool rooms)
        {
            var labels = new List<Label>();
            if (view == null || (!ids && !rooms)) return labels;
            foreach (Kind kind in Kinds)
            {
                bool isRoom = kind.Category == DB.BuiltInCategory.OST_Rooms;
                if (isRoom ? !(ids || rooms) : !ids) continue;
                if (!isRoom && labels.Count >= MaxBadges) break;
                IList<DB.Element> elements;
                try
                {
                    elements = new DB.FilteredElementCollector(doc, view.Id).OfCategory(kind.Category).WhereElementIsNotElementType().ToElements();
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException)
                {
                    continue;
                }
                int taken = 0;
                foreach (DB.Element element in elements.OrderBy(e => e.Id.Value))
                {
                    if (taken >= (isRoom && rooms ? 60 : kind.Cap) || (!isRoom && labels.Count >= MaxBadges)) break;
                    DB.XYZ anchor = Anchor(element);
                    if (anchor == null) continue;
                    double x = Units.FtToMm(anchor.X), y = Units.FtToMm(anchor.Y);
                    if (x < boundsMm[0] || x > boundsMm[2] || y < boundsMm[1] || y > boundsMm[3]) continue;
                    var label = new Label
                    {
                        Tag = kind.Prefix + ":" + element.Id.Value.ToString(CultureInfo.InvariantCulture),
                        Id = element.Id.Value,
                        Category = SafeCategory(element),
                        X = x,
                        Y = y,
                        Color = kind.Color,
                        IsRoom = isRoom
                    };
                    if (isRoom && element is Room room) label.Text = RoomText(room);
                    labels.Add(label);
                    taken++;
                }
            }
            return labels;
        }

        /// <summary>Draws the requested overlays; returns the new image.</summary>
        public static Raster Draw(Raster image, double[] boundsMm, List<string> overlay, List<Label> labels)
        {
            double mmPerPx = (boundsMm[2] - boundsMm[0]) / image.Width;
            double mmPerPxY = (boundsMm[3] - boundsMm[1]) / image.Height;
            Func<double, double> px = x => (x - boundsMm[0]) / mmPerPx;
            Func<double, double> py = y => (boundsMm[3] - y) / mmPerPxY;
            double font = Math.Max(10, Math.Min(15, image.LongEdge / 100.0));
            var typeface = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
            var bold = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);

            return image.Render(dc =>
            {
                if (overlay.Contains(Coords)) DrawCoords(dc, image, boundsMm, px, py, font, typeface);
                var placed = new List<Rect>();
                if (overlay.Contains(Rooms))
                {
                    foreach (Label room in labels.Where(l => l.IsRoom && l.Text != null))
                    {
                        FormattedText text = Text(room.Text, bold, font + 1, new SolidColorBrush(Color.FromRgb(183, 28, 28)));
                        var box = new Rect(px(room.X) - text.Width / 2 - 4, py(room.Y) - text.Height / 2 - 2, text.Width + 8, text.Height + 4);
                        dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(225, 255, 255, 255)), new Pen(new SolidColorBrush(Color.FromRgb(183, 28, 28)), 1), box, 3, 3);
                        dc.DrawText(text, new Point(box.X + 4, box.Y + 2));
                        placed.Add(box);
                    }
                }
                if (overlay.Contains(Ids))
                {
                    foreach (Label label in labels.Where(l => !l.IsRoom || !overlay.Contains(Rooms)))
                    {
                        double ax = px(label.X), ay = py(label.Y);
                        FormattedText text = Text(label.Tag, typeface, font, Brushes.White);
                        double w = text.Width + 8, h = text.Height + 2;
                        Rect box = Nudge(ax, ay, w, h, placed, image.Width, image.Height);
                        var fill = new SolidColorBrush(Color.FromArgb(235, label.Color.R, label.Color.G, label.Color.B));
                        dc.DrawLine(new Pen(fill, 1), new Point(ax, ay), new Point(Math.Max(box.Left, Math.Min(ax, box.Right)), Math.Max(box.Top, Math.Min(ay, box.Bottom))));
                        dc.DrawEllipse(fill, new Pen(Brushes.White, 1), new Point(ax, ay), 3, 3);
                        dc.DrawRoundedRectangle(fill, new Pen(Brushes.White, 1), box, h / 2, h / 2);
                        dc.DrawText(text, new Point(box.X + 4, box.Y + 1));
                        placed.Add(box);
                    }
                }
            });
        }

        /// <summary>data.overlay_labels: [tag, id, category, x, y] (mm).</summary>
        public static Dictionary<string, object> Table(List<Label> labels)
        {
            var table = new TableBuilder(new[] { "tag", "id", "category", "x", "y" });
            foreach (Label l in labels) table.Add(l.Tag, l.Id, l.Category, Units.Number(l.X, 0), Units.Number(l.Y, 0));
            return table.ToWire();
        }

        /// <summary>A round mm step giving at most 8 lines along the longer side.</summary>
        public static double StepFor(double spanMm)
        {
            foreach (double step in Steps)
            {
                if (spanMm / step <= 8) return step;
            }
            return Steps[Steps.Length - 1] * Math.Ceiling(spanMm / (8 * Steps[Steps.Length - 1]));
        }

        private static void DrawCoords(DrawingContext dc, Raster image, double[] b, Func<double, double> px, Func<double, double> py, double font, Typeface typeface)
        {
            double step = StepFor(Math.Max(b[2] - b[0], b[3] - b[1]));
            var line = new Pen(new SolidColorBrush(Color.FromArgb(110, 25, 118, 210)), 1) { DashStyle = DashStyles.Dash };
            var tag = new SolidColorBrush(Color.FromArgb(230, 255, 255, 255));
            var ink = new SolidColorBrush(Color.FromRgb(13, 71, 161));
            var edge = new Pen(new SolidColorBrush(Color.FromArgb(160, 25, 118, 210)), 1);
            for (double x = Math.Ceiling(b[0] / step) * step; x <= b[2] + 1e-6; x += step)
            {
                double p = Math.Round(px(x)) + 0.5;
                dc.DrawLine(line, new Point(p, 0), new Point(p, image.Height));
                FormattedText text = Text(Mm(x), typeface, font - 1, ink);
                double left = Math.Max(0, Math.Min(image.Width - text.Width - 4, p - text.Width / 2 - 2));
                var box = new Rect(left, 1, text.Width + 4, text.Height);
                dc.DrawRectangle(tag, edge, box);
                dc.DrawText(text, new Point(box.X + 2, box.Y));
            }
            for (double y = Math.Ceiling(b[1] / step) * step; y <= b[3] + 1e-6; y += step)
            {
                double p = Math.Round(py(y)) + 0.5;
                dc.DrawLine(line, new Point(0, p), new Point(image.Width, p));
                FormattedText text = Text(Mm(y), typeface, font - 1, ink);
                double top = Math.Max(0, Math.Min(image.Height - text.Height - 1, p - text.Height / 2));
                var box = new Rect(1, top, text.Width + 4, text.Height);
                dc.DrawRectangle(tag, edge, box);
                dc.DrawText(text, new Point(box.X + 2, box.Y));
            }
            FormattedText unit = Text("mm, grid " + Mm(step), typeface, font - 1, ink);
            var legend = new Rect(image.Width - unit.Width - 8, image.Height - unit.Height - 4, unit.Width + 6, unit.Height + 2);
            dc.DrawRectangle(tag, edge, legend);
            dc.DrawText(unit, new Point(legend.X + 3, legend.Y + 1));
        }

        /// <summary>A badge box near (ax, ay) that overlaps no earlier badge when possible.</summary>
        private static Rect Nudge(double ax, double ay, double w, double h, List<Rect> placed, int width, int height)
        {
            var offsets = new List<Point> { new Point(6, -h - 4), new Point(6, 4), new Point(-w - 6, -h - 4), new Point(-w - 6, 4), new Point(-w / 2, -h - 8), new Point(-w / 2, 8) };
            for (int ring = 1; ring <= 4; ring++)
            {
                offsets.Add(new Point(6, -h - 4 - ring * (h + 2)));
                offsets.Add(new Point(6, 4 + ring * (h + 2)));
                offsets.Add(new Point(-w - 6, -h - 4 - ring * (h + 2)));
                offsets.Add(new Point(-w - 6, 4 + ring * (h + 2)));
            }
            Rect first = Rect.Empty;
            foreach (Point o in offsets)
            {
                var box = new Rect(Clamp(ax + o.X, 0, width - w), Clamp(ay + o.Y, 0, height - h), w, h);
                if (first.IsEmpty) first = box;
                if (!placed.Any(p => p.IntersectsWith(box))) return box;
            }
            return first;
        }

        private static double Clamp(double v, double min, double max) => max < min ? min : v < min ? min : v > max ? max : v;

        private static FormattedText Text(string text, Typeface typeface, double size, Brush brush)
        {
            return new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, size, brush, 1.0);
        }

        private static string Mm(double value) => Math.Round(value).ToString("0", CultureInfo.InvariantCulture);

        private static DB.XYZ Anchor(DB.Element element)
        {
            try
            {
                if (element is Room room)
                {
                    RoomSpatial spatial = RoomSpatial.Of(room);
                    if (spatial != null) return spatial.Center;
                    return (room.Location as DB.LocationPoint)?.Point;
                }
                if (element.Location is DB.LocationPoint point) return point.Point;
                if (element.Location is DB.LocationCurve curve) return curve.Curve.Evaluate(0.5, true);
                DB.BoundingBoxXYZ box = element.get_BoundingBox(null);
                return box == null ? null : (box.Min + box.Max) / 2;
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                return null;
            }
        }

        private static string RoomText(Room room)
        {
            double area = 0;
            try { area = Units.M2(room.Area); } catch (Autodesk.Revit.Exceptions.ApplicationException) { area = 0; }
            string name = RoomSpatial.NameOf(room);
            string number = RoomSpatial.SafeNumber(room);
            return (string.IsNullOrEmpty(name) ? "Room" : name) + (string.IsNullOrEmpty(number) ? string.Empty : " #" + number) +
                   (area > 0 ? " (" + area.ToString("0.0", CultureInfo.InvariantCulture) + " m²)" : string.Empty);
        }

        private static string SafeCategory(DB.Element element)
        {
            try { return element.Category?.Name; } catch { return null; }
        }
    }
}
