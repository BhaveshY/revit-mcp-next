using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;

namespace RevitMcpNext.Addin
{
    /// <summary>
    /// modify_elements everyday edits: offset (perpendicular copy or move of straight curve elements), trim_extend (to the
    /// plan intersection with a wall, grid, reference plane or line), copy_parameters (instance values from a source
    /// element) and renumber (spatial numbering of Mark/Number/grid names, values freed first so swaps never clash).
    /// </summary>
    internal static partial class ModifyElementsOps
    {
        // -------------------------------------------------------------------------------------------------------------
        // offset
        // -------------------------------------------------------------------------------------------------------------

        [Op("modify_elements.offset")]
        public static void Offset(ChangeContext c)
        {
            PayloadReader a = ModifySupport.Args(c);
            List<Element> elements = ModifySupport.Targets(c, a);
            double distance = a.Mm("distance");
            if (Math.Abs(distance) < Tolerance) throw OpException.InvalidArgs(a.Field("distance"), "must not be 0 (mm; + = left of the line's start->end, - = right)");
            bool copy = a.Bool("copy", true);
            if (!copy) ModifySupport.RefusePinned(c, a, elements, "offset");

            var skipped = new List<List<object>>();
            var rows = new List<object>();
            foreach (Element element in elements)
            {
                Line line = StraightCurve(element) as Line;
                if (line == null)
                {
                    skipped.Add(ModifySupport.Skip(element.Id, "it has no straight location line"));
                    continue;
                }
                var flat = new XYZ(line.Direction.X, line.Direction.Y, 0);
                if (flat.GetLength() < 1e-9)
                {
                    skipped.Add(ModifySupport.Skip(element.Id, "its line is vertical"));
                    continue;
                }
                flat = flat.Normalize();
                XYZ vector = new XYZ(-flat.Y, flat.X, 0) * distance;
                if (copy)
                {
                    ICollection<ElementId> copies = ElementTransformUtils.CopyElement(c.Doc, element.Id, vector);
                    c.Created(copies);
                    rows.Add(new List<object> { element.Id.Value, copies.Select(id => (object)id.Value).FirstOrDefault() });
                }
                else
                {
                    ModifySupport.WithUnpinned(new[] { element }, () => ElementTransformUtils.MoveElement(c.Doc, element.Id, vector));
                    c.Modified(element, "move", ModifySupport.PointMm(vector));
                    rows.Add(new List<object> { element.Id.Value, element.Id.Value });
                }
            }
            if (rows.Count == 0)
            {
                throw new OpException(ErrorCodes.UnsupportedOp, "Nothing was offset: " + Convert.ToString(skipped.FirstOrDefault()?[1], CultureInfo.InvariantCulture) + ".",
                    new Dictionary<string, object> { ["hint"] = "offset works on straight walls, beams, pipes, ducts and lines" });
            }
            var data = new Dictionary<string, object> { ["offset"] = rows, ["distance"] = Units.Mm(distance), ["copy"] = copy, ["cols"] = new List<object> { "source", "result" } };
            ModifySupport.ReportSkipped(c, data, skipped, "offset");
            c.Data(data);
            c.Summary((copy ? "offset copies of " : "offset ") + ModifySupport.Count(rows.Count, "element") + " by " + Convert.ToString(Units.Mm(distance), CultureInfo.InvariantCulture) + " mm" +
                      (distance > 0 ? " (left)" : " (right)"));
        }

        // -------------------------------------------------------------------------------------------------------------
        // trim_extend
        // -------------------------------------------------------------------------------------------------------------

        [Op("modify_elements.trim_extend")]
        public static void TrimExtend(ChangeContext c)
        {
            PayloadReader a = ModifySupport.Args(c);
            List<Element> elements = ModifySupport.Targets(c, a);
            ModifySupport.RefusePinned(c, a, elements, "trim or extend");
            Element boundary = BoundaryElement(c, a);
            Line edge = BoundaryLine(boundary, a.Field("with"));

            var skipped = new List<List<object>>();
            var table = new TableBuilder(new[] { "id", "end", "from", "to" });
            double shortCurve = c.Doc.Application.ShortCurveTolerance;
            foreach (Element element in elements)
            {
                if (element.Id == boundary.Id) continue;
                Line line = StraightCurve(element) as Line;
                if (line == null || (!(element.Location is LocationCurve) && !(element is CurveElement)))
                {
                    skipped.Add(ModifySupport.Skip(element.Id, "it has no straight location line"));
                    continue;
                }
                XYZ s = line.GetEndPoint(0), e = line.GetEndPoint(1);
                double? t = IntersectXY(s, e, edge.GetEndPoint(0), edge.GetEndPoint(1));
                if (!t.HasValue)
                {
                    skipped.Add(ModifySupport.Skip(element.Id, "it is parallel to the boundary"));
                    continue;
                }
                double tt = t.Value;
                bool moveEnd = tt >= 0.5;
                XYZ hit = s + (e - s) * tt;
                XYZ newStart = moveEnd ? s : hit;
                XYZ newEnd = moveEnd ? hit : e;
                if (newStart.DistanceTo(newEnd) < shortCurve)
                {
                    skipped.Add(ModifySupport.Skip(element.Id, "the result would be too short"));
                    continue;
                }
                XYZ old = moveEnd ? e : s;
                if (old.DistanceTo(hit) < Units.MmToFt(0.5))
                {
                    skipped.Add(ModifySupport.Skip(element.Id, "it already ends at the boundary"));
                    continue;
                }
                List<object> before = new List<object> { ModifySupport.PointMm(s), ModifySupport.PointMm(e) };
                try
                {
                    ModifySupport.WithUnpinned(new[] { element }, () => SetCurve(element, Line.CreateBound(newStart, newEnd)));
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException ex)
                {
                    skipped.Add(ModifySupport.Skip(element.Id, "Revit refused the new end (" + ex.Message + ")"));
                    continue;
                }
                c.Modified(element, "curve", before);
                table.Add(element.Id.Value, moveEnd ? "end" : "start", ModifySupport.PointMm(old), ModifySupport.PointMm(hit));
            }
            if (table.Rows.Count == 0)
            {
                throw new OpException(ErrorCodes.UnsupportedOp, "Nothing was trimmed or extended: " + Convert.ToString(skipped.FirstOrDefault()?[1], CultureInfo.InvariantCulture) + ".",
                    new Dictionary<string, object> { ["hint"] = "trim_extend works on straight walls, beams, pipes, ducts and lines that are not parallel to with" });
            }
            var data = new Dictionary<string, object> { ["with"] = boundary.Id.Value, ["changed"] = table.ToWire() };
            ModifySupport.ReportSkipped(c, data, skipped, "trimmed or extended");
            c.Data(data);
            c.Summary("trimmed/extended " + ModifySupport.Count(table.Rows.Count, "element") + " to " + (Rows.CategoryLabel(boundary) ?? "element") + " " +
                      (boundary is Grid grid ? grid.Name : boundary.Id.Value.ToString(CultureInfo.InvariantCulture)));
        }

        /// <summary>with: an id/handle, or a grid/reference plane name.</summary>
        private static Element BoundaryElement(ChangeContext c, PayloadReader a)
        {
            if (!a.Has("with")) throw OpException.InvalidArgs(a.Field("with"), "is required (a wall, grid, reference plane or line to trim/extend to)");
            string text = a.Str("with");
            if (!string.IsNullOrWhiteSpace(text) && Resolve.ById<Element>(c.Doc, text) == null && !IsHandle(text))
            {
                List<Element> named = new FilteredElementCollector(c.Doc).WherePasses(new ElementMulticlassFilter(new List<Type> { typeof(Grid), typeof(ReferencePlane) }))
                    .Where(e => Resolve.Eq(e.Name, text)).ToList();
                if (named.Count == 1) return named[0];
                if (named.Count > 1) throw OpException.Ambiguous(a.Field("with"), "grid or reference plane", text, named.Select(e => e.Name + " (id " + e.Id.Value.ToString(CultureInfo.InvariantCulture) + ")"));
            }
            List<Element> others = ModifySupport.Others(c, a, "with");
            if (others.Count == 0) throw OpException.NotFound(a.Field("with"), "element", text ?? "with");
            if (others.Count > 1) c.Warn(WarningCodes.ParamIgnored, "with names " + others.Count.ToString(CultureInfo.InvariantCulture) + " elements; trimming to the first");
            return others[0];
        }

        private static bool IsHandle(string text)
        {
            string t = text.Trim();
            return string.Equals(t, "last", StringComparison.OrdinalIgnoreCase) || string.Equals(t, "selection", StringComparison.OrdinalIgnoreCase) ||
                   System.Text.RegularExpressions.Regex.IsMatch(t, "^r[0-9]+$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        }

        private static Line BoundaryLine(Element boundary, string param)
        {
            Line line = null;
            switch (boundary)
            {
                case Grid grid:
                    line = grid.Curve as Line;
                    break;
                case ReferencePlane plane:
                    if (Math.Abs(plane.Normal.Z) < 1e-6) line = Line.CreateBound(plane.BubbleEnd, plane.FreeEnd);
                    break;
                default:
                    line = StraightCurve(boundary) as Line;
                    break;
            }
            if (line == null || new XYZ(line.Direction.X, line.Direction.Y, 0).GetLength() < 1e-9)
            {
                throw OpException.InvalidArgs(param, "element " + boundary.Id.Value.ToString(CultureInfo.InvariantCulture) + " has no straight plan line (give a wall, straight grid, vertical reference plane or line)");
            }
            return line;
        }

        /// <summary>Parameter t along s→e of the XY intersection with the infinite line a→b; null when parallel.</summary>
        private static double? IntersectXY(XYZ s, XYZ e, XYZ a, XYZ b)
        {
            double rx = e.X - s.X, ry = e.Y - s.Y, qx = b.X - a.X, qy = b.Y - a.Y;
            double denominator = rx * qy - ry * qx;
            double scale = Math.Sqrt(rx * rx + ry * ry) * Math.Sqrt(qx * qx + qy * qy);
            if (scale < 1e-12 || Math.Abs(denominator) / scale < 1e-6) return null;
            return ((a.X - s.X) * qy - (a.Y - s.Y) * qx) / denominator;
        }

        /// <summary>The location line of a curve element (model/detail lines: their geometry curve).</summary>
        private static Curve StraightCurve(Element element)
        {
            try
            {
                if (element is CurveElement curveElement) return curveElement.GeometryCurve;
                return (element?.Location as LocationCurve)?.Curve;
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                return null;
            }
        }

        // -------------------------------------------------------------------------------------------------------------
        // copy_parameters
        // -------------------------------------------------------------------------------------------------------------

        [Op("modify_elements.copy_parameters")]
        public static void CopyParameters(ChangeContext c)
        {
            PayloadReader a = ModifySupport.Args(c);
            string sourceText = a.Str("source");
            if (string.IsNullOrWhiteSpace(sourceText)) throw OpException.InvalidArgs(a.Field("source"), "is required (the element id to copy values from)");
            Element source = Resolve.ById<Element>(c.Doc, sourceText) ?? throw OpException.NotFound(a.Field("source"), "element", sourceText);
            List<Element> targets = ModifySupport.Targets(c, a).Where(e => e.Id != source.Id).ToList();
            if (targets.Count == 0) throw OpException.InvalidArgs(a.Field("ids"), "names only the source element; give the elements to copy to");

            List<Parameter> sourceParams;
            List<string> names = a.Strs("params");
            if (names.Count > 0)
            {
                sourceParams = new List<Parameter>();
                for (int index = 0; index < names.Count; index++) sourceParams.Add(ParamValues.Require(source, names[index], a.Field("params") + "[" + index.ToString(CultureInfo.InvariantCulture) + "]"));
            }
            else
            {
                sourceParams = source.Parameters.Cast<Parameter>()
                    .Where(p => p?.Definition != null && !p.IsReadOnly && p.StorageType != StorageType.None && !ParamValues.BuiltInOf(p).HasValue && p.HasValue)
                    .Where(p => !string.Equals(p.Definition.Name, "Mark", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (sourceParams.Count == 0)
                {
                    throw OpException.InvalidArgs(a.Field("params"), "element " + source.Id.Value.ToString(CultureInfo.InvariantCulture) + " has no writable shared or project parameters with a value; name the params to copy",
                        new Dictionary<string, object> { ["op"] = "copy_parameters", ["source"] = sourceText, ["params"] = new List<object> { "Comments" } });
                }
            }

            var skipped = new List<List<object>>();
            var echo = new List<object>();
            int written = 0;
            int touched = 0;
            foreach (Element target in targets)
            {
                var changed = new List<object>();
                foreach (Parameter from in sourceParams)
                {
                    string key = ParamValues.KeyOf(from);
                    Parameter to = ParamValues.Resolve(target, key);
                    if (to == null) { skipped.Add(ModifySupport.Skip(target.Id, "no parameter '" + key + "'")); continue; }
                    if (to.IsReadOnly) { skipped.Add(ModifySupport.Skip(target.Id, "'" + key + "' is read-only")); continue; }
                    if (to.StorageType != from.StorageType) { skipped.Add(ModifySupport.Skip(target.Id, "'" + key + "' has another data type")); continue; }
                    object before = ParamValues.Get(to, c.Doc);
                    if (!CopyValue(from, to)) continue;
                    object after = ParamValues.Get(to, c.Doc);
                    if (Equals(before, after) || (before != null && after != null && string.Equals(Convert.ToString(before, CultureInfo.InvariantCulture), Convert.ToString(after, CultureInfo.InvariantCulture), StringComparison.Ordinal))) continue;
                    c.Modified(target, "param:" + ParamValues.KeyOf(to), before);
                    changed.Add(key);
                    written++;
                }
                if (changed.Count > 0)
                {
                    touched++;
                    if (echo.Count < 50) echo.Add(new List<object> { target.Id.Value, changed });
                }
            }
            var data = new Dictionary<string, object>
            {
                ["source"] = source.Id.Value,
                ["params"] = sourceParams.Select(p => (object)ParamValues.KeyOf(p)).ToList(),
                ["values_written"] = written,
                ["elements_changed"] = touched,
                ["changed"] = echo
            };
            ModifySupport.ReportSkipped(c, data, skipped, "copied");
            c.Data(data);
            c.Summary("copied " + ModifySupport.Count(written, "value") + " from element " + source.Id.Value.ToString(CultureInfo.InvariantCulture) + " to " +
                      ModifySupport.Count(touched, "element") + (written == 0 ? " (all targets already had these values)" : string.Empty));
        }

        private static bool CopyValue(Parameter from, Parameter to)
        {
            try
            {
                switch (from.StorageType)
                {
                    case StorageType.String: return to.Set(from.AsString() ?? string.Empty);
                    case StorageType.Integer: return to.Set(from.AsInteger());
                    case StorageType.Double: return to.Set(from.AsDouble());
                    case StorageType.ElementId: return to.Set(from.AsElementId());
                    default: return false;
                }
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                return false;
            }
        }

        // -------------------------------------------------------------------------------------------------------------
        // renumber
        // -------------------------------------------------------------------------------------------------------------

        private sealed class NumberSlot
        {
            public Element Element;
            public Parameter Parameter;
            public XYZ Anchor;
            public string Group = string.Empty;
            public string Before;
            public string After;
        }

        [Op("modify_elements.renumber")]
        public static void Renumber(ChangeContext c)
        {
            PayloadReader a = ModifySupport.Args(c);
            List<Element> elements = ModifySupport.Targets(c, a);
            string param = a.Str("param");
            string prefix = a.Str("prefix") ?? string.Empty;
            int start = a.Int("start_number", 1);
            int pad = a.Int("pad", 0);
            if (pad < 0 || pad > 12) throw OpException.InvalidArgs(a.Field("pad"), "must be 0-12 digits");
            string order = a.Enum("order", "left_to_right", "left_to_right", "top_to_bottom", "clockwise", "by_room");

            var skipped = new List<List<object>>();
            var slots = new List<NumberSlot>();
            foreach (Element element in elements)
            {
                if (order == "by_room" && element is SpatialElement)
                {
                    skipped.Add(ModifySupport.Skip(element.Id, "by_room numbers elements inside rooms, not rooms themselves"));
                    continue;
                }
                Parameter parameter = NumberParameter(element, param);
                bool gridName = parameter == null && element is Grid && (param == null || Resolve.Eq(param, "Name"));
                if (!gridName)
                {
                    if (parameter == null) { skipped.Add(ModifySupport.Skip(element.Id, "no parameter '" + (param ?? "Mark") + "'")); continue; }
                    if (parameter.IsReadOnly) { skipped.Add(ModifySupport.Skip(element.Id, "'" + ParamValues.KeyOf(parameter) + "' is read-only")); continue; }
                    if (parameter.StorageType != StorageType.String) { skipped.Add(ModifySupport.Skip(element.Id, "'" + ParamValues.KeyOf(parameter) + "' is not a text parameter")); continue; }
                }
                slots.Add(new NumberSlot
                {
                    Element = element,
                    Parameter = parameter,
                    Anchor = ModifySupport.CenterOf(new[] { element }),
                    Before = gridName ? element.Name : parameter.AsString()
                });
            }
            if (slots.Count == 0)
            {
                throw OpException.InvalidArgs(a.Field("param"), "none of the elements has a writable text parameter '" + (param ?? "Mark") + "'" +
                    (skipped.Count > 0 ? " (" + Convert.ToString(skipped[0][1], CultureInfo.InvariantCulture) + ")" : string.Empty));
            }

            Func<int, string> format = n => n.ToString(CultureInfo.InvariantCulture).PadLeft(pad, '0');
            if (order == "by_room")
            {
                int unplaced = 0;
                foreach (NumberSlot slot in slots) slot.Group = RoomNumberOf(c.Doc, slot.Element, slot.Anchor);
                foreach (IGrouping<string, NumberSlot> group in slots.GroupBy(s => s.Group).OrderBy(g => g.Key, NaturalComparer.Instance))
                {
                    int n = start;
                    foreach (NumberSlot slot in Sorted(group.ToList(), "left_to_right"))
                    {
                        slot.After = group.Key.Length == 0 ? prefix + format(n) : prefix + group.Key + "-" + format(n);
                        n++;
                    }
                    if (group.Key.Length == 0) unplaced = group.Count();
                }
                if (unplaced > 0) c.Warn(WarningCodes.PartialResult, ModifySupport.Count(unplaced, "element") + " are in no room; numbered " + prefix + format(start) + "... without a room number");
            }
            else
            {
                int n = start;
                foreach (NumberSlot slot in Sorted(slots, order)) slot.After = prefix + format(n++);
            }

            EnsureFreeNumbers(c, slots, a);
            // Free every value first so a renumbering that swaps values never collides with itself (sheet numbers, grid names).
            // Use only Revit-safe name characters (no ~, which NamingUtils.IsValidName forbids).
            string tag = "_mcp_" + Guid.NewGuid().ToString("N").Substring(0, 6) + "_";
            int index = 0;
            var changedSlots = slots.Where(s => !string.Equals(s.Before, s.After, StringComparison.Ordinal)).ToList();
            var freed = new HashSet<long>();
            foreach (NumberSlot slot in changedSlots)
            {
                if (Write(slot, tag + (index++).ToString(CultureInfo.InvariantCulture), out string err)) freed.Add(slot.Element.Id.Value);
                else skipped.Add(ModifySupport.Skip(slot.Element.Id, err ?? "Revit refused the new value"));
            }
            var table = new TableBuilder(new[] { "id", "before", "after" });
            foreach (NumberSlot slot in changedSlots)
            {
                if (!freed.Contains(slot.Element.Id.Value)) continue;
                if (!Write(slot, slot.After, out string err))
                {
                    // Restore previous value if the final write failed.
                    Write(slot, slot.Before ?? string.Empty, out _);
                    skipped.Add(ModifySupport.Skip(slot.Element.Id, err ?? "Revit refused '" + slot.After + "'"));
                    continue;
                }
                c.Modified(slot.Element, slot.Parameter == null ? "name" : "param:" + ParamValues.KeyOf(slot.Parameter), slot.Before);
                table.Add(slot.Element.Id.Value, slot.Before, slot.After);
            }
            var data = new Dictionary<string, object> { ["order"] = order, ["param"] = slots[0].Parameter == null ? "Name" : ParamValues.KeyOf(slots[0].Parameter), ["renumbered"] = table.ToWire() };
            ModifySupport.ReportSkipped(c, data, skipped, "renumbered");
            c.Data(data);
            c.Summary("renumbered " + ModifySupport.Count(table.Rows.Count, "element") + " (" + order.Replace('_', ' ') + ")" +
                      (table.Rows.Count < slots.Count ? "; " + (slots.Count - table.Rows.Count).ToString(CultureInfo.InvariantCulture) + " already had their number" : string.Empty));
        }

        /// <summary>param, else Number for rooms/spaces/sheets, Mark for everything else (null for grids: their name).</summary>
        private static Parameter NumberParameter(Element element, string param)
        {
            if (!string.IsNullOrWhiteSpace(param))
            {
                if (element is Grid && Resolve.Eq(param, "Name")) return null;
                return ParamValues.Resolve(element, param);
            }
            try
            {
                if (element is SpatialElement) return element.get_Parameter(BuiltInParameter.ROOM_NUMBER);
                if (element is ViewSheet) return element.get_Parameter(BuiltInParameter.SHEET_NUMBER);
                if (element is Grid) return null;
                return element.get_Parameter(BuiltInParameter.ALL_MODEL_MARK);
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                return null;
            }
        }

        private static bool Write(NumberSlot slot, string value, out string error)
        {
            error = null;
            try
            {
                if (slot.Parameter == null)
                {
                    slot.Element.Name = value;
                    return true;
                }
                if (slot.Parameter.Set(value)) return true;
                error = "Revit refused setting '" + ParamValues.KeyOf(slot.Parameter) + "' to '" + value + "'";
                return false;
            }
            catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException || ex is ArgumentException)
            {
                error = ex.Message;
                return false;
            }
        }

        /// <summary>Sheet numbers and grid names must be unique: a target value used by an element outside the set is NAME_TAKEN.</summary>
        private static void EnsureFreeNumbers(ChangeContext c, List<NumberSlot> slots, PayloadReader a)
        {
            var mine = new HashSet<long>(slots.Select(s => s.Element.Id.Value));
            HashSet<string> taken = null;
            if (slots.Any(s => s.Element is ViewSheet && s.Parameter != null && ParamValues.BuiltInOf(s.Parameter) == BuiltInParameter.SHEET_NUMBER))
            {
                taken = new HashSet<string>(new FilteredElementCollector(c.Doc).OfClass(typeof(ViewSheet)).Where(e => !mine.Contains(e.Id.Value)).Select(e => ((ViewSheet)e).SheetNumber), StringComparer.OrdinalIgnoreCase);
            }
            else if (slots.Any(s => s.Element is Grid && s.Parameter == null))
            {
                taken = new HashSet<string>(new FilteredElementCollector(c.Doc).OfClass(typeof(Grid)).Where(e => !mine.Contains(e.Id.Value)).Select(e => e.Name), StringComparer.OrdinalIgnoreCase);
            }
            if (taken == null) return;
            NumberSlot clash = slots.FirstOrDefault(s => taken.Contains(s.After ?? string.Empty));
            if (clash != null)
            {
                throw new OpException(ErrorCodes.NameTaken, "'" + clash.After + "' is already used by another element outside this renumbering; nothing was changed.",
                    new Dictionary<string, object> { ["param"] = a.Has("prefix") ? a.Field("prefix") : a.Field("start_number"), ["value"] = clash.After });
            }
        }

        private static List<NumberSlot> Sorted(List<NumberSlot> slots, string order)
        {
            double tol = Units.MmToFt(1);
            Func<double, double> q = v => Math.Round(v / tol);
            switch (order)
            {
                case "top_to_bottom":
                    return slots.OrderByDescending(s => q(s.Anchor.Y)).ThenBy(s => q(s.Anchor.X)).ToList();
                case "clockwise":
                {
                    double cx = slots.Average(s => s.Anchor.X), cy = slots.Average(s => s.Anchor.Y);
                    return slots.OrderBy(s =>
                    {
                        double angle = Math.Atan2(s.Anchor.X - cx, s.Anchor.Y - cy);
                        return angle < 0 ? angle + 2 * Math.PI : angle;
                    }).ThenBy(s => (s.Anchor.X - cx) * (s.Anchor.X - cx) + (s.Anchor.Y - cy) * (s.Anchor.Y - cy)).ToList();
                }
                default:
                    return slots.OrderBy(s => q(s.Anchor.X)).ThenByDescending(s => q(s.Anchor.Y)).ToList();
            }
        }

        /// <summary>The number of the room an element belongs to: doors/windows ToRoom, FromRoom, Room; else the room at its point.</summary>
        private static string RoomNumberOf(Document doc, Element element, XYZ anchor)
        {
            Room room = null;
            try
            {
                if (element is FamilyInstance instance) room = instance.ToRoom ?? instance.FromRoom ?? instance.Room;
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                room = null;
            }
            if (room == null && anchor != null)
            {
                try
                {
                    XYZ probe = anchor;
                    Level level = ModifySupport.LevelOf(element);
                    if (level != null) probe = new XYZ(anchor.X, anchor.Y, Math.Max(anchor.Z, level.ProjectElevation + Units.MmToFt(300)));
                    room = doc.GetRoomAtPoint(probe);
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException)
                {
                    room = null;
                }
            }
            if (room == null) return string.Empty;
            try { return room.Number ?? string.Empty; } catch (Autodesk.Revit.Exceptions.ApplicationException) { return string.Empty; }
        }
    }
}
