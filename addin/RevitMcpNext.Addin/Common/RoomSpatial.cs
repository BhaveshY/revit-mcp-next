using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;

namespace RevitMcpNext.Addin
{
    /// <summary>
    /// The plan layout of one placed room, from its finish boundary: bbox, centre, simplified outer polygon and the
    /// walls that bound it, each with its compass side (project axes: +Y = north, +X = east), the part of its location
    /// line that faces the room, whether it is exterior, and its doors/windows. Shared by describe_elements (room_spatial),
    /// list rooms detail:"full" (bbox, walls) and place_family op=place room=.
    /// </summary>
    internal sealed class RoomSpatial
    {
        public Room Room { get; private set; }
        public Level Level { get; private set; }
        /// <summary>[x0,y0,x1,y1] in feet.</summary>
        public double[] Box { get; private set; }
        public XYZ Center { get; private set; }
        public List<XYZ> Polygon { get; private set; } = new List<XYZ>();
        public List<RoomWall> Walls { get; private set; } = new List<RoomWall>();

        /// <summary>One wall that bounds the room.</summary>
        internal sealed class RoomWall
        {
            public Wall Wall;
            /// <summary>north | south | east | west (direction from the room to the wall).</summary>
            public string Side;
            /// <summary>The room's part of the wall location line (feet, z of the room level).</summary>
            public XYZ Start;
            public XYZ End;
            /// <summary>Unit normal pointing out of the room (XY).</summary>
            public XYZ Outward;
            /// <summary>The room face of the wall: the boundary segment's ends (finish face).</summary>
            public XYZ FaceStart;
            public XYZ FaceEnd;
            public bool Exterior;
            public List<FamilyInstance> Inserts = new List<FamilyInstance>();

            public double Length => Start.DistanceTo(End);
            public XYZ Mid => (Start + End) / 2;

            public string Label => Side + " " + Wall.Id.Value.ToString(CultureInfo.InvariantCulture) + " (" + Math.Round(Units.FtToMm(Length)).ToString(CultureInfo.InvariantCulture) +
                                   " mm" + (Exterior ? ", exterior" : string.Empty) + ")";
        }

        /// <summary>The layout of a placed room, or null when it is unplaced or not enclosed.</summary>
        public static RoomSpatial Of(Room room)
        {
            if (room == null || room.Location == null) return null;
            double area;
            try { area = room.Area; } catch { area = 0; }
            if (area <= 1e-9) return null;
            IList<IList<BoundarySegment>> loops;
            try { loops = room.GetBoundarySegments(new SpatialElementBoundaryOptions()); }
            catch { return null; }
            if (loops == null || loops.Count == 0) return null;

            Document doc = room.Document;
            var result = new RoomSpatial { Room = room, Level = doc.GetElement(room.LevelId) as Level };
            double z = result.Level?.ProjectElevation ?? 0;

            // Outer loop = the loop with the largest bbox.
            IList<BoundarySegment> outer = loops.OrderByDescending(l => LoopExtent(l)).First();
            foreach (BoundarySegment segment in outer)
            {
                Curve curve = SafeCurve(segment);
                if (curve == null) continue;
                result.Polygon.Add(Flat(curve.GetEndPoint(0), z));
                if (!(curve is Line))
                {
                    // Arcs and splines: a few points along the curve.
                    for (int i = 1; i < 4; i++) result.Polygon.Add(Flat(curve.Evaluate(i / 4.0, true), z));
                }
            }
            result.Polygon = Simplify(result.Polygon);
            if (result.Polygon.Count < 3) return null;
            double x0 = result.Polygon.Min(p => p.X), y0 = result.Polygon.Min(p => p.Y), x1 = result.Polygon.Max(p => p.X), y1 = result.Polygon.Max(p => p.Y);
            result.Box = new[] { x0, y0, x1, y1 };
            XYZ boxCenter = new XYZ((x0 + x1) / 2, (y0 + y1) / 2, z);
            XYZ location = (room.Location as LocationPoint)?.Point;
            result.Center = location != null && Inside(room, location) ? Flat(location, z) : boxCenter;
            XYZ reference = Inside(room, boxCenter) ? boxCenter : result.Center;

            var byWall = new Dictionary<long, RoomWall>();
            Phase phase = SafePhase(room);
            foreach (IList<BoundarySegment> loop in loops)
            {
                foreach (BoundarySegment segment in loop)
                {
                    if (!(doc.GetElement(segment.ElementId) is Wall wall)) continue;
                    Curve face = SafeCurve(segment);
                    if (!(wall.Location is LocationCurve location2) || face == null) continue;
                    Curve line = location2.Curve;
                    XYZ a = Flat(face.GetEndPoint(0), z), b = Flat(face.GetEndPoint(1), z);
                    XYZ pa = Flat(Project(line, a), z), pb = Flat(Project(line, b), z);
                    if (pa.DistanceTo(pb) < Units.MmToFt(1)) continue;
                    XYZ dir = (b - a).Normalize();
                    var normal = new XYZ(dir.Y, -dir.X, 0);
                    XYZ faceMid = (a + b) / 2;
                    // The outward normal points from the room towards the wall line.
                    XYZ lineMid = (pa + pb) / 2;
                    XYZ toWall = lineMid - faceMid;
                    if (toWall.GetLength() > 1e-6) { if (normal.DotProduct(toWall) < 0) normal = normal.Negate(); }
                    else if (normal.DotProduct(faceMid - reference) < 0) normal = normal.Negate();

                    long key = wall.Id.Value;
                    if (byWall.TryGetValue(key, out RoomWall existing))
                    {
                        // Several segments on one wall: keep the longest stretch for side/along, extend the span.
                        if (pa.DistanceTo(pb) <= existing.Length) continue;
                    }
                    byWall[key] = new RoomWall
                    {
                        Wall = wall,
                        Start = pa,
                        End = pb,
                        FaceStart = a,
                        FaceEnd = b,
                        Outward = normal,
                        Side = SideOf(normal),
                        Exterior = IsExterior(doc, wall, faceMid, normal, z, phase)
                    };
                }
            }
            foreach (RoomWall w in byWall.Values)
            {
                foreach (FamilyInstance insert in Inserts(w.Wall))
                {
                    XYZ at = (insert.Location as LocationPoint)?.Point;
                    if (at == null) continue;
                    if (OnSpan(w, at)) w.Inserts.Add(insert);
                }
            }
            result.Walls = byWall.Values.OrderBy(w => SideOrder(w.Side)).ThenByDescending(w => w.Length).ToList();
            return result;
        }

        // -------------------------------------------------------------------------------------------------------------
        // Wire forms
        // -------------------------------------------------------------------------------------------------------------

        /// <summary>describe_elements room_spatial: bbox_mm, center_mm, polygon_mm, walls[].</summary>
        public Dictionary<string, object> ToWire()
        {
            return new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["bbox_mm"] = BoxMm(),
                ["center_mm"] = OutputJson.Point2(Center),
                ["polygon_mm"] = Polygon.Select(p => (object)OutputJson.Point2(p)).ToList(),
                ["walls"] = Walls.Select(w => (object)new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    ["id"] = w.Wall.Id.Value,
                    ["side"] = w.Side,
                    ["start"] = OutputJson.Point2(w.Start),
                    ["end"] = OutputJson.Point2(w.End),
                    ["midpoint"] = OutputJson.Point2(w.Mid),
                    ["length_mm"] = Units.Number(Units.FtToMm(w.Length), 0),
                    ["exterior"] = w.Exterior,
                    ["inserts"] = w.Inserts.Select(i => (object)new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        ["id"] = i.Id.Value,
                        ["category"] = SafeCategory(i),
                        ["at"] = OutputJson.Point2((i.Location as LocationPoint)?.Point)
                    }).ToList()
                }).ToList()
            };
        }

        /// <summary>[x0,y0,x1,y1] mm (rounded to 1 mm).</summary>
        public List<object> BoxMm()
        {
            return Box.Select(v => Units.Number(Units.FtToMm(v), 0)).ToList();
        }

        /// <summary>list rooms detail:"full": compact "side:id" per bounding wall, e.g. ["N:304601","E:304602"].</summary>
        public List<object> WallSummary()
        {
            return Walls.Select(w => (object)(char.ToUpperInvariant(w.Side[0]) + ":" + w.Wall.Id.Value.ToString(CultureInfo.InvariantCulture))).ToList();
        }

        // -------------------------------------------------------------------------------------------------------------
        // Lookup
        // -------------------------------------------------------------------------------------------------------------

        /// <summary>A placed room by id, number or name (exact, then case-insensitive), optionally on one level.</summary>
        public static Room FindRoom(Document doc, string value, string param, Level level = null)
        {
            string text = (value ?? string.Empty).Trim();
            if (text.Length == 0) throw OpException.InvalidArgs(param, "give a room name, number or id");
            Room byId = Resolve.ById<Room>(doc, text);
            if (byId != null) return byId;
            List<Room> rooms = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType().OfType<Room>()
                .Where(r => r.Location != null && (level == null || r.LevelId == level.Id)).ToList();
            List<Room> byNumber = rooms.Where(r => Resolve.Eq(SafeNumber(r), text)).ToList();
            if (byNumber.Count == 1) return byNumber[0];
            List<Room> byName = rooms.Where(r => Resolve.Eq(NameOf(r), text)).ToList();
            if (byName.Count == 1) return byName[0];
            List<Room> matches = byNumber.Count > 1 ? byNumber : byName;
            if (matches.Count > 1) throw OpException.Ambiguous(param, "room", value, matches.Select(Label));
            throw OpException.NotFound(param, "room", value, Resolve.Closest(text, rooms.Select(Label)));
        }

        public static string Label(Room room)
        {
            return NameOf(room) + " #" + SafeNumber(room) + " (id " + room.Id.Value.ToString(CultureInfo.InvariantCulture) + ")";
        }

        public static string NameOf(Room room)
        {
            try
            {
                Parameter p = room.get_Parameter(BuiltInParameter.ROOM_NAME);
                string name = p?.AsString();
                return string.IsNullOrEmpty(name) ? room.Name : name;
            }
            catch
            {
                return string.Empty;
            }
        }

        public static string SafeNumber(Room room)
        {
            try { return room.Number ?? string.Empty; } catch { return string.Empty; }
        }

        // -------------------------------------------------------------------------------------------------------------
        // Geometry helpers
        // -------------------------------------------------------------------------------------------------------------

        /// <summary>The point at <paramref name="along"/> (0-1) of the room's span of the wall.</summary>
        public static XYZ AlongSpan(RoomWall wall, double fraction)
        {
            return wall.Start + (wall.End - wall.Start) * fraction;
        }

        /// <summary>The room face point at <paramref name="fraction"/> moved <paramref name="inwardFt"/> into the room.</summary>
        public static XYZ Inward(RoomWall wall, double fraction, double inwardFt)
        {
            XYZ face = wall.FaceStart + (wall.FaceEnd - wall.FaceStart) * fraction;
            return face - wall.Outward * inwardFt;
        }

        private static bool OnSpan(RoomWall w, XYZ at)
        {
            XYZ d = w.End - w.Start;
            double len = d.GetLength();
            if (len < 1e-9) return false;
            double t = (new XYZ(at.X, at.Y, w.Start.Z) - w.Start).DotProduct(d / len);
            return t >= -Units.MmToFt(1) && t <= len + Units.MmToFt(1);
        }

        private static IEnumerable<FamilyInstance> Inserts(Wall wall)
        {
            IList<ElementId> ids;
            try { ids = wall.FindInserts(true, false, false, false); } catch { yield break; }
            foreach (ElementId id in ids)
            {
                if (wall.Document.GetElement(id) is FamilyInstance instance) yield return instance;
            }
        }

        private static bool IsExterior(Document doc, Wall wall, XYZ faceMid, XYZ outward, double z, Phase phase)
        {
            try
            {
                Parameter function = wall.WallType?.get_Parameter(BuiltInParameter.FUNCTION_PARAM);
                if (function != null && function.HasValue && function.AsInteger() == (int)WallFunction.Exterior) return true;
            }
            catch
            {
                // Fall through to the room test.
            }
            try
            {
                double beyond = wall.Width + Units.MmToFt(300);
                XYZ probe = new XYZ(faceMid.X, faceMid.Y, z + Units.MmToFt(1000)) + outward * beyond;
                Room other = phase != null ? doc.GetRoomAtPoint(probe, phase) : doc.GetRoomAtPoint(probe);
                return other == null;
            }
            catch
            {
                return false;
            }
        }

        private static Phase SafePhase(Room room)
        {
            try
            {
                Parameter p = room.get_Parameter(BuiltInParameter.ROOM_PHASE);
                return p == null ? null : room.Document.GetElement(p.AsElementId()) as Phase;
            }
            catch
            {
                return null;
            }
        }

        private static bool Inside(Room room, XYZ point)
        {
            try
            {
                double z = (room.Document.GetElement(room.LevelId) as Level)?.ProjectElevation ?? point.Z;
                return room.IsPointInRoom(new XYZ(point.X, point.Y, z + Units.MmToFt(500)));
            }
            catch
            {
                return false;
            }
        }

        private static string SideOf(XYZ outward)
        {
            if (Math.Abs(outward.X) > Math.Abs(outward.Y)) return outward.X > 0 ? "east" : "west";
            return outward.Y > 0 ? "north" : "south";
        }

        private static int SideOrder(string side)
        {
            switch (side)
            {
                case "north": return 0;
                case "east": return 1;
                case "south": return 2;
                default: return 3;
            }
        }

        private static XYZ Project(Curve line, XYZ point)
        {
            XYZ probe = new XYZ(point.X, point.Y, line.GetEndPoint(0).Z);
            IntersectionResult hit;
            try { hit = line.Project(probe); } catch { hit = null; }
            return hit?.XYZPoint ?? probe;
        }

        private static Curve SafeCurve(BoundarySegment segment)
        {
            try { return segment.GetCurve(); } catch { return null; }
        }

        private static double LoopExtent(IList<BoundarySegment> loop)
        {
            var pts = loop.Select(SafeCurve).Where(c => c != null).Select(c => c.GetEndPoint(0)).ToList();
            if (pts.Count == 0) return 0;
            return (pts.Max(p => p.X) - pts.Min(p => p.X)) * (pts.Max(p => p.Y) - pts.Min(p => p.Y));
        }

        private static XYZ Flat(XYZ p, double z) => new XYZ(p.X, p.Y, z);

        /// <summary>Drops duplicate and collinear points (1 mm tolerance).</summary>
        private static List<XYZ> Simplify(List<XYZ> points)
        {
            double tol = Units.MmToFt(1);
            var dedup = new List<XYZ>();
            foreach (XYZ p in points)
            {
                if (dedup.Count == 0 || dedup[dedup.Count - 1].DistanceTo(p) > tol) dedup.Add(p);
            }
            if (dedup.Count > 1 && dedup[0].DistanceTo(dedup[dedup.Count - 1]) <= tol) dedup.RemoveAt(dedup.Count - 1);
            bool changed = true;
            while (changed && dedup.Count > 3)
            {
                changed = false;
                for (int i = 0; i < dedup.Count; i++)
                {
                    XYZ prev = dedup[(i + dedup.Count - 1) % dedup.Count], cur = dedup[i], next = dedup[(i + 1) % dedup.Count];
                    XYZ a = cur - prev, b = next - cur;
                    double cross = a.X * b.Y - a.Y * b.X;
                    if (Math.Abs(cross) <= tol * Math.Max(a.GetLength(), b.GetLength()) && a.DotProduct(b) > 0)
                    {
                        dedup.RemoveAt(i);
                        changed = true;
                        break;
                    }
                }
            }
            return dedup;
        }

        private static string SafeCategory(Element element)
        {
            try { return element.Category?.Name; } catch { return null; }
        }
    }
}
