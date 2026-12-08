using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;

namespace RevitMcpNext.Addin
{
    /// <summary>
    /// annotate auto_dimension (plan views): grids → one chain per parallel grid set outside the grids (plus an overall
    /// dimension with 3+ grids); walls → one chain per wall direction through the unique wall lines (collinear walls within
    /// 50 mm count once); rooms → interior width and depth between the room-facing faces of opposite bounding walls.
    /// Groups with fewer than 2 distinct references are skipped; a group Revit refuses is skipped with PARTIAL_RESULT.
    /// </summary>
    internal static partial class DimensionOps
    {
        private const double AutoDistanceMm = 1500;
        private const double OverallStepMm = 800;
        private const double CollinearMm = 50;
        private const double ParallelCross = 1e-3;

        private sealed class AutoGroup
        {
            public XYZ Direction;
            public readonly List<Element> Members = new List<Element>();
        }

        [Op("annotate.auto_dimension")]
        public static void AutoDimension(ChangeContext c)
        {
            Document doc = c.Doc;
            View view = AnnotationSupport.AnnotationView(c, "automatic dimensions", allowSheet: false, allow3D: false);
            if (!(view is ViewPlan))
            {
                throw OpException.InvalidArgs(c.Args.Field("view"), "'" + view.Name + "' is a " + view.ViewType + "; auto_dimension works in plan views");
            }
            Plane plane = AnnotationSupport.ViewPlane(view);
            double distance = c.Has("distance") ? c.Mm("distance") : Units.MmToFt(AutoDistanceMm);
            if (distance < 0) throw OpException.InvalidArgs(c.Args.Field("distance"), "must be 0 or more (mm outside the elements)");
            string mode = c.Args.Enum("mode", "centers", "centers", "faces", "exterior", "core");
            DimensionType type = c.Has("type") ? LinearType(c) : null;
            string target = c.Has("target") ? c.Args.Enum("target", null, "grids", "walls", "rooms") : null;

            List<Element> elements;
            if (c.Has("ids") || c.Has("from"))
            {
                elements = c.Elements(c.Has("ids") ? "ids" : "from").ToList();
            }
            else if (target != null)
            {
                elements = Collect(doc, view, target);
            }
            else
            {
                throw OpException.InvalidArgs("target", "give target (grids, walls or rooms) or ids/from (the walls to dimension)",
                    new Dictionary<string, object> { ["op"] = "auto_dimension", ["view"] = view.Name, ["target"] = "grids" });
            }

            var created = new List<ElementId>();
            var table = new TableBuilder(new[] { "target", "direction", "refs", "dimension" });
            var skipped = new List<List<object>>();
            List<Grid> grids = elements.OfType<Grid>().Where(g => g.Curve is Line).ToList();
            List<Wall> walls = elements.OfType<Wall>().Where(w => (w.Location as LocationCurve)?.Curve is Line && SafeKind(w) != WallKind.Curtain).ToList();
            List<Room> rooms = elements.OfType<Room>().ToList();
            if (grids.Count + walls.Count + rooms.Count == 0)
            {
                throw new OpException(ErrorCodes.NotFound, "No straight " + (target ?? "grids, walls or rooms") + " to dimension in '" + view.Name + "'.",
                    new Dictionary<string, object> { ["param"] = c.Has("ids") || c.Has("from") ? "ids" : "target", ["kind"] = target ?? "element", ["value"] = view.Name, ["candidates"] = new List<object>() });
            }

            if (grids.Count > 0) DimensionGrids(c, doc, view, plane, grids, distance, type, created, table, skipped);
            if (walls.Count > 0) DimensionWalls(c, doc, view, plane, walls, distance, mode, type, created, table, skipped);
            if (rooms.Count > 0) DimensionRooms(c, doc, view, plane, rooms, type, created, table, skipped);

            if (created.Count == 0)
            {
                string reason = skipped.Count > 0 ? Convert.ToString(skipped[0][1], CultureInfo.InvariantCulture) : "no group had 2 distinct references";
                throw new OpException(ErrorCodes.RevitRefused, "No dimension was created in '" + view.Name + "': " + reason + ".",
                    new Dictionary<string, object> { ["apiMessage"] = reason });
            }
            foreach (ElementId id in created) c.Created(id);
            c.Output("dimension", created[0]);
            var data = new Dictionary<string, object>
            {
                ["view"] = view.Name,
                ["created"] = created.Count,
                ["ids"] = created.Select(id => (object)id.Value).ToList(),
                ["dimensions"] = table.ToWire()
            };
            ModifySupport.ReportSkipped(c, data, skipped, "dimensioned");
            c.Data(data);
            c.Summary("created " + AnnotationSupport.Count(created.Count, "dimension") + " in '" + view.Name + "' (" +
                      string.Join(", ", new[] { Part(grids.Count, "grid"), Part(walls.Count, "wall"), Part(rooms.Count, "room") }.Where(p => p != null)) + ")");
        }

        // ---------------------------------------------------------------------------------------------------------
        // Grids
        // ---------------------------------------------------------------------------------------------------------

        private static void DimensionGrids(ChangeContext c, Document doc, View view, Plane plane, List<Grid> grids, double distance, DimensionType type,
            List<ElementId> created, TableBuilder table, List<List<object>> skipped)
        {
            foreach (AutoGroup group in Parallel(grids.Cast<Element>(), e => ((Line)((Grid)e).Curve).Direction))
            {
                XYZ d = group.Direction, p = Perp(d);
                var positions = new List<KeyValuePair<double, Reference>>();
                double alongMin = double.MaxValue;
                foreach (Grid grid in group.Members.Cast<Grid>())
                {
                    Line line = (Line)grid.Curve;
                    alongMin = Math.Min(alongMin, Math.Min(Dot(line.GetEndPoint(0), d), Dot(line.GetEndPoint(1), d)));
                    double position = Dot(line.GetEndPoint(0), p);
                    if (positions.Any(x => Math.Abs(x.Key - position) < Units.MmToFt(1))) continue;
                    positions.Add(new KeyValuePair<double, Reference>(position, new Reference(grid)));
                }
                string label = DirectionLabel(d, "grids");
                if (positions.Count < 2)
                {
                    skipped.Add(new List<object> { group.Members[0].Id.Value, label + ": fewer than 2 distinct grids" });
                    continue;
                }
                positions.Sort((a, b) => a.Key.CompareTo(b.Key));
                double along = alongMin - distance;
                TryChain(c, doc, view, plane, positions, d, p, along, type, "grids", label, created, table, skipped);
                if (positions.Count >= 3)
                {
                    var ends = new List<KeyValuePair<double, Reference>> { positions[0], positions[positions.Count - 1] };
                    TryChain(c, doc, view, plane, ends, d, p, along - Units.MmToFt(OverallStepMm), type, "grids", label + " overall", created, table, skipped);
                }
            }
        }

        // ---------------------------------------------------------------------------------------------------------
        // Walls
        // ---------------------------------------------------------------------------------------------------------

        private static void DimensionWalls(ChangeContext c, Document doc, View view, Plane plane, List<Wall> walls, double distance, string mode, DimensionType type,
            List<ElementId> created, TableBuilder table, List<List<object>> skipped)
        {
            foreach (AutoGroup group in Parallel(walls.Cast<Element>(), e => ((Line)((LocationCurve)e.Location).Curve).Direction))
            {
                XYZ d = group.Direction, p = Perp(d);
                string label = DirectionLabel(d, "walls");
                double alongMin = double.MaxValue;
                var lines = new List<double>();
                var references = new List<KeyValuePair<double, Reference>>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (Wall wall in group.Members.Cast<Wall>().OrderBy(w => Dot(((LocationCurve)w.Location).Curve.GetEndPoint(0), p)))
                {
                    Line line = (Line)((LocationCurve)wall.Location).Curve;
                    alongMin = Math.Min(alongMin, Math.Min(Dot(line.GetEndPoint(0), d), Dot(line.GetEndPoint(1), d)));
                    double position = Dot(line.GetEndPoint(0), p);
                    if (lines.Any(x => Math.Abs(x - position) < Units.MmToFt(CollinearMm))) continue;
                    lines.Add(position);
                    List<Reference> refs;
                    try { refs = DimensionReferences.For(wall, view, p, mode, c); }
                    catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException || ex is OpException) { continue; }
                    foreach (Reference reference in refs)
                    {
                        string key;
                        try { key = reference.ConvertToStableRepresentation(doc); } catch (Autodesk.Revit.Exceptions.ApplicationException) { key = Guid.NewGuid().ToString("N"); }
                        if (!seen.Add(key)) continue;
                        references.Add(new KeyValuePair<double, Reference>(PositionOf(doc, wall, reference, p, position), reference));
                    }
                }
                if (lines.Count < 2 || references.Count < 2)
                {
                    skipped.Add(new List<object> { group.Members[0].Id.Value, label + ": fewer than 2 distinct wall lines" });
                    continue;
                }
                references.Sort((a, b) => a.Key.CompareTo(b.Key));
                TryChain(c, doc, view, plane, references, d, p, alongMin - distance, type, "walls", label, created, table, skipped);
            }
        }

        /// <summary>The position of a reference across the walls (a planar face's origin; else the wall line).</summary>
        private static double PositionOf(Document doc, Wall wall, Reference reference, XYZ p, double fallback)
        {
            try
            {
                if (wall.GetGeometryObjectFromReference(reference) is PlanarFace face) return Dot(face.Origin, p);
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                // Not a face reference (centre line).
            }
            return fallback;
        }

        // ---------------------------------------------------------------------------------------------------------
        // Rooms
        // ---------------------------------------------------------------------------------------------------------

        private static void DimensionRooms(ChangeContext c, Document doc, View view, Plane plane, List<Room> rooms, DimensionType type,
            List<ElementId> created, TableBuilder table, List<List<object>> skipped)
        {
            foreach (Room room in rooms)
            {
                RoomSpatial spatial = RoomSpatial.Of(room);
                string label = "room " + RoomSpatial.Label(room);
                if (spatial == null)
                {
                    skipped.Add(new List<object> { room.Id.Value, label + " is unplaced or not enclosed" });
                    continue;
                }
                double w = spatial.Box[2] - spatial.Box[0], h = spatial.Box[3] - spatial.Box[1];
                bool any = false;
                any |= RoomPair(c, doc, view, plane, spatial, "south", "north", XYZ.BasisY, spatial.Center.X + Math.Min(Units.MmToFt(600), w / 4), type, label + " depth", created, table, skipped);
                any |= RoomPair(c, doc, view, plane, spatial, "west", "east", XYZ.BasisX, spatial.Center.Y - Math.Min(Units.MmToFt(600), h / 4), type, label + " width", created, table, skipped);
                if (!any) skipped.Add(new List<object> { room.Id.Value, label + ": no opposite bounding walls" });
            }
        }

        /// <summary>One interior dimension between the room faces of the longest <paramref name="a"/> and <paramref name="b"/> walls.</summary>
        private static bool RoomPair(ChangeContext c, Document doc, View view, Plane plane, RoomSpatial spatial, string a, string b, XYZ axis, double across, DimensionType type,
            string label, List<ElementId> created, TableBuilder table, List<List<object>> skipped)
        {
            RoomSpatial.RoomWall first = spatial.Walls.Where(w => w.Side == a).OrderByDescending(w => w.Length).FirstOrDefault();
            RoomSpatial.RoomWall second = spatial.Walls.Where(w => w.Side == b).OrderByDescending(w => w.Length).FirstOrDefault();
            if (first == null || second == null || first.Wall.Id == second.Wall.Id) return false;
            Tuple<Reference, double> ra = RoomFace(first, axis), rb = RoomFace(second, axis);
            if (ra == null || rb == null || Math.Abs(ra.Item2 - rb.Item2) < Units.MmToFt(10)) return false;
            XYZ along = axis.IsAlmostEqualTo(XYZ.BasisY) ? XYZ.BasisX : XYZ.BasisY;
            var refs = new List<KeyValuePair<double, Reference>> { new KeyValuePair<double, Reference>(ra.Item2, ra.Item1), new KeyValuePair<double, Reference>(rb.Item2, rb.Item1) };
            refs.Sort((x, y) => x.Key.CompareTo(y.Key));
            return TryChain(c, doc, view, plane, refs, along, axis, across, type, "rooms", label, created, table, skipped);
        }

        /// <summary>The side face of the wall that faces the room (nearest the room's finish boundary) and its position on <paramref name="axis"/>.</summary>
        private static Tuple<Reference, double> RoomFace(RoomSpatial.RoomWall roomWall, XYZ axis)
        {
            Tuple<Reference, double> best = null;
            double bestDistance = double.MaxValue;
            XYZ finish = (roomWall.FaceStart + roomWall.FaceEnd) / 2;
            foreach (ShellLayerType side in new[] { ShellLayerType.Exterior, ShellLayerType.Interior })
            {
                IList<Reference> faces;
                try { faces = HostObjectUtils.GetSideFaces(roomWall.Wall, side); } catch (Autodesk.Revit.Exceptions.ApplicationException) { continue; }
                foreach (Reference reference in faces.Where(r => r != null))
                {
                    if (!(roomWall.Wall.GetGeometryObjectFromReference(reference) is PlanarFace face)) continue;
                    if (Math.Abs(face.FaceNormal.DotProduct(axis)) < 0.99) continue;
                    double gap = Math.Abs((finish - face.Origin).DotProduct(face.FaceNormal));
                    if (gap < bestDistance)
                    {
                        bestDistance = gap;
                        best = Tuple.Create(reference, Dot(face.Origin, axis));
                    }
                }
            }
            return best;
        }

        // ---------------------------------------------------------------------------------------------------------
        // Shared
        // ---------------------------------------------------------------------------------------------------------

        /// <summary>
        /// A dimension through the sorted references, its line running along <paramref name="p"/> (across the elements) at
        /// coordinate <paramref name="along"/> on <paramref name="d"/>. False (and a skipped row) when Revit refuses it.
        /// </summary>
        private static bool TryChain(ChangeContext c, Document doc, View view, Plane plane, List<KeyValuePair<double, Reference>> refs, XYZ d, XYZ p, double along,
            DimensionType type, string target, string label, List<ElementId> created, TableBuilder table, List<List<object>> skipped)
        {
            double pad = Units.MmToFt(500);
            double z = plane.Origin.Z;
            XYZ start = d * along + p * (refs[0].Key - pad);
            XYZ end = d * along + p * (refs[refs.Count - 1].Key + pad);
            var array = new ReferenceArray();
            foreach (KeyValuePair<double, Reference> pair in refs) array.Append(pair.Value);
            try
            {
                Line line = Line.CreateBound(new XYZ(start.X, start.Y, z), new XYZ(end.X, end.Y, z));
                Dimension dimension = Create(doc, view, line, array, type);
                created.Add(dimension.Id);
                table.Add(target, label, refs.Count, dimension.Id.Value);
                return true;
            }
            catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException || ex is OpException || ex is ArgumentException)
            {
                skipped.Add(new List<object> { null, label + ": Revit refused the dimension (" + ex.Message + ")" });
                return false;
            }
        }

        private static List<Element> Collect(Document doc, View view, string target)
        {
            var collector = new FilteredElementCollector(doc, view.Id).WhereElementIsNotElementType();
            switch (target)
            {
                case "grids": return collector.OfClass(typeof(Grid)).ToElements().ToList();
                case "walls": return collector.OfClass(typeof(Wall)).ToElements().ToList();
                default: return collector.OfCategory(BuiltInCategory.OST_Rooms).ToElements().OfType<Room>().Where(r => SafeArea(r) > 1e-9).Cast<Element>().ToList();
            }
        }

        /// <summary>Elements grouped by parallel plan direction; each group's direction is canonical (+X half-plane).</summary>
        private static List<AutoGroup> Parallel(IEnumerable<Element> elements, Func<Element, XYZ> direction)
        {
            var groups = new List<AutoGroup>();
            foreach (Element element in elements)
            {
                XYZ raw = direction(element);
                var flat = new XYZ(raw.X, raw.Y, 0);
                if (flat.GetLength() < 1e-9) continue;
                flat = flat.Normalize();
                if (flat.X < -1e-9 || (Math.Abs(flat.X) <= 1e-9 && flat.Y < 0)) flat = flat.Negate();
                AutoGroup group = groups.FirstOrDefault(g => Math.Abs(g.Direction.X * flat.Y - g.Direction.Y * flat.X) < ParallelCross);
                if (group == null)
                {
                    group = new AutoGroup { Direction = flat };
                    groups.Add(group);
                }
                group.Members.Add(element);
            }
            return groups;
        }

        private static XYZ Perp(XYZ d) => new XYZ(-d.Y, d.X, 0);

        private static double Dot(XYZ point, XYZ axis) => point.X * axis.X + point.Y * axis.Y;

        private static string DirectionLabel(XYZ d, string what)
        {
            if (Math.Abs(d.Y) < 1e-3) return what + " along X";
            if (Math.Abs(d.X) < 1e-3) return what + " along Y";
            return what + " at " + Math.Round(Units.RadToDeg(Math.Atan2(d.Y, d.X))).ToString(CultureInfo.InvariantCulture) + " deg";
        }

        private static string Part(int n, string noun) => n == 0 ? null : AnnotationSupport.Count(n, noun);

        private static WallKind SafeKind(Wall wall)
        {
            try { return wall.WallType.Kind; } catch (Autodesk.Revit.Exceptions.ApplicationException) { return WallKind.Unknown; }
        }

        private static double SafeArea(Room room)
        {
            try { return room.Area; } catch (Autodesk.Revit.Exceptions.ApplicationException) { return 0; }
        }
    }
}
