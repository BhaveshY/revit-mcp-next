using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;

namespace RevitMcpNext.Addin
{
    /// <summary>
    /// check_model design_qa: four fast, practical BIM checks in one call. rooms (unplaced / not enclosed), duplicates
    /// (same category and type at the same spot; walls with the same ends), untagged doors/windows/rooms in a plan view,
    /// and sheet_overflow (viewports reaching more than 5 mm outside the titleblock). Each check lists up to 20 samples.
    /// </summary>
    internal static partial class CheckModelOps
    {
        private const int QaSamples = 20;
        private const int QaMaxPairs = 30;
        private const double QaPointMm = 5;
        private const double QaWallEndMm = 10;
        private const double QaOverflowMm = 5;

        [Op("check_model.design_qa")]
        public static OpResult DesignQa(RequestContext ctx)
        {
            Document doc = ctx.Doc;
            ReadKit.IgnoreOthers(ctx, "check design_qa", "view");

            ctx.Progress("rooms");
            Dictionary<string, object> rooms = QaRooms(doc);
            ctx.Progress("duplicates");
            Dictionary<string, object> duplicates = QaDuplicates(ctx, doc);
            ctx.Progress("untagged");
            Dictionary<string, object> untagged = QaUntagged(ctx, doc);
            ctx.Progress("sheet overflow");
            Dictionary<string, object> overflow = QaSheetOverflow(doc);

            int Issues(Dictionary<string, object> check) => check.TryGetValue("count", out object n) && n is int i ? i : 0;
            int total = Issues(rooms) + Issues(duplicates) + Issues(untagged) + Issues(overflow);
            string summary = "design QA: " + ReadKit.Count(total, "issue") + " (rooms " + Issues(rooms).ToString(CultureInfo.InvariantCulture) +
                             ", duplicates " + Issues(duplicates).ToString(CultureInfo.InvariantCulture) +
                             ", untagged " + Issues(untagged).ToString(CultureInfo.InvariantCulture) +
                             ", sheet overflow " + Issues(overflow).ToString(CultureInfo.InvariantCulture) + ")";
            var data = new Dictionary<string, object>
            {
                ["summary"] = summary,
                ["checks"] = new Dictionary<string, object>
                {
                    ["rooms"] = rooms,
                    ["duplicates"] = duplicates,
                    ["untagged"] = untagged,
                    ["sheet_overflow"] = overflow
                },
                ["total_issues"] = total
            };
            return OpResult.Success(data, summary);
        }

        // ---------------------------------------------------------------------------------------------------------

        private static Dictionary<string, object> QaRooms(Document doc)
        {
            var rows = new List<object>();
            int unplaced = 0, notEnclosed = 0;
            foreach (Room room in new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType().OfType<Room>())
            {
                double area;
                try { area = room.Area; } catch { area = 0; }
                if (area > 1e-9) continue;
                string status = room.Location == null ? "unplaced" : "not enclosed";
                if (status == "unplaced") unplaced++;
                else notEnclosed++;
                if (rows.Count < QaSamples)
                {
                    string level = null;
                    try { level = doc.GetElement(room.LevelId)?.Name; } catch { level = null; }
                    rows.Add(new List<object> { room.Id.Value, RoomSpatial.SafeNumber(room), RoomSpatial.NameOf(room), level, status });
                }
            }
            var result = new Dictionary<string, object>
            {
                ["count"] = unplaced + notEnclosed,
                ["unplaced"] = unplaced,
                ["not_enclosed"] = notEnclosed,
                ["cols"] = new List<object> { "id", "number", "name", "level", "status" },
                ["rows"] = rows
            };
            if (unplaced + notEnclosed > 0) result["next"] = "place unplaced rooms (create_elements op=room) or close the boundaries; delete unwanted ones with modify_elements op=delete";
            return result;
        }

        private static Dictionary<string, object> QaDuplicates(RequestContext ctx, Document doc)
        {
            var pairs = new List<object>();
            int total = 0;
            bool partial = false;
            var seen = new Dictionary<string, ElementId>(StringComparer.Ordinal);
            double point = Units.MmToFt(QaPointMm), wallEnd = Units.MmToFt(QaWallEndMm);
            int scanned = 0;
            foreach (Element element in new FilteredElementCollector(doc).WhereElementIsNotElementType().WherePasses(new ElementMulticlassFilter(new List<Type> { typeof(FamilyInstance), typeof(Wall) })))
            {
                if (ctx.ShouldYield(scanned++))
                {
                    partial = true;
                    break;
                }
                string key = DuplicateKey(element, point, wallEnd);
                if (key == null) continue;
                if (seen.TryGetValue(key, out ElementId first))
                {
                    total++;
                    if (pairs.Count < QaMaxPairs) pairs.Add(new List<object> { first.Value, element.Id.Value, Rows.CategoryLabel(element), ReadKit.SafeName(element) });
                }
                else
                {
                    seen[key] = element.Id;
                }
            }
            if (partial) ctx.Warn(WarningCodes.PartialResult, "duplicates: stopped at the time budget after " + scanned.ToString("N0", CultureInfo.InvariantCulture) + " elements");
            var result = new Dictionary<string, object>
            {
                ["count"] = total,
                ["cols"] = new List<object> { "keep", "duplicate", "category", "type" },
                ["rows"] = pairs
            };
            if (total > 0) result["next"] = "modify_elements {\"op\":\"delete\",\"ids\":[<duplicate ids>]} after the user confirms";
            return result;
        }

        /// <summary>category|type|anchor on a 5 mm grid (walls: both ends on a 10 mm grid, order-independent); null to skip.</summary>
        private static string DuplicateKey(Element element, double point, double wallEnd)
        {
            Category category;
            try { category = element.Category; } catch { return null; }
            if (category == null || category.CategoryType != CategoryType.Model) return null;
            long optionId = -1, phaseId = -1;
            try { optionId = element.DesignOption?.Id.Value ?? -1; } catch { }
            try { phaseId = element.CreatedPhaseId?.Value ?? -1; } catch { }
            string head = category.Id.Value.ToString(CultureInfo.InvariantCulture) + "|" + element.GetTypeId().Value.ToString(CultureInfo.InvariantCulture) + "|" +
                          optionId.ToString(CultureInfo.InvariantCulture) + "|" + phaseId.ToString(CultureInfo.InvariantCulture) + "|";
            if (element is Wall wall)
            {
                if (!(wall.Location is LocationCurve location)) return null;
                Curve curve = location.Curve;
                double baseOff = 0;
                try { baseOff = wall.get_Parameter(BuiltInParameter.WALL_BASE_OFFSET)?.AsDouble() ?? 0; } catch { baseOff = 0; }
                string a = Snap(curve.GetEndPoint(0), wallEnd), b = Snap(curve.GetEndPoint(1), wallEnd);
                string mid = curve is Line ? string.Empty : "|" + Snap(curve.Evaluate(0.5, true), wallEnd);
                string zOff = Math.Round(baseOff / wallEnd).ToString(CultureInfo.InvariantCulture);
                return head + zOff + "|" + (string.CompareOrdinal(a, b) < 0 ? a + "|" + b : b + "|" + a) + mid;
            }
            if (element is FamilyInstance instance)
            {
                try
                {
                    if (instance.SuperComponent != null) return null;
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException)
                {
                    return null;
                }
                XYZ anchor = Geometry.AnchorOf(element);
                if (anchor == null) return null;
                if (element.Location is LocationCurve beam)
                {
                    string a = Snap(beam.Curve.GetEndPoint(0), point), b = Snap(beam.Curve.GetEndPoint(1), point);
                    return head + (string.CompareOrdinal(a, b) < 0 ? a + "|" + b : b + "|" + a);
                }
                return head + Snap(anchor, point);
            }
            return null;
        }

        private static string Snap(XYZ p, double grid)
        {
            return Math.Round(p.X / grid).ToString(CultureInfo.InvariantCulture) + "," + Math.Round(p.Y / grid).ToString(CultureInfo.InvariantCulture) + "," +
                   Math.Round(p.Z / grid).ToString(CultureInfo.InvariantCulture);
        }

        private static Dictionary<string, object> QaUntagged(RequestContext ctx, Document doc)
        {
            View view;
            if (ctx.Args.Has("view")) view = Resolve.View(doc, ctx.Args.Str("view"), "view", ctx.UiDoc);
            else
            {
                try { view = ctx.UiDoc?.ActiveView ?? doc.ActiveView; } catch { view = null; }
            }
            if (!(view is ViewPlan) || view.IsTemplate)
            {
                return new Dictionary<string, object>
                {
                    ["count"] = 0,
                    ["skipped"] = view == null ? "no active view" : "'" + view.Name + "' is not a plan view",
                    ["next"] = "check_model {\"check\":\"design_qa\",\"view\":\"<plan view>\"}"
                };
            }

            HashSet<long> tagged = AnnotationSupport.TaggedIn(doc, view);
            var byCategory = new Dictionary<string, object>();
            var categories = new List<string>();
            int total = 0;
            foreach (KeyValuePair<string, BuiltInCategory> pair in new[]
            {
                new KeyValuePair<string, BuiltInCategory>("Doors", BuiltInCategory.OST_Doors),
                new KeyValuePair<string, BuiltInCategory>("Windows", BuiltInCategory.OST_Windows),
                new KeyValuePair<string, BuiltInCategory>("Rooms", BuiltInCategory.OST_Rooms)
            })
            {
                List<Element> visible = new FilteredElementCollector(doc, view.Id).OfCategory(pair.Value).WhereElementIsNotElementType().ToElements()
                    .Where(e => !(e is Room room) || SafeArea(room) > 1e-9).ToList();
                List<long> missing = visible.Where(e => !tagged.Contains(e.Id.Value)).Select(e => e.Id.Value).ToList();
                total += missing.Count;
                if (missing.Count > 0) categories.Add(pair.Key);
                byCategory[pair.Key] = new Dictionary<string, object>
                {
                    ["untagged"] = missing.Count,
                    ["of"] = visible.Count,
                    ["ids"] = missing.Take(QaSamples).Cast<object>().ToList()
                };
            }
            var result = new Dictionary<string, object> { ["count"] = total, ["view"] = view.Name, ["categories"] = byCategory };
            if (categories.Count > 0)
            {
                result["next"] = "annotate {\"op\":\"tag_all\",\"view\":\"" + view.Name.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\",\"category\":[" +
                                 string.Join(",", categories.Select(n => "\"" + n + "\"")) + "]}";
            }
            return result;
        }

        private static double SafeArea(Room room)
        {
            try { return room.Area; } catch { return 0; }
        }

        private static Dictionary<string, object> QaSheetOverflow(Document doc)
        {
            var rows = new List<object>();
            int total = 0, checkedSheets = 0;
            double limit = Units.MmToFt(QaOverflowMm);
            foreach (ViewSheet sheet in new FilteredElementCollector(doc).OfClass(typeof(ViewSheet)).Cast<ViewSheet>())
            {
                if (sheet.IsPlaceholder || sheet.IsTemplate) continue;
                BoundingBoxXYZ titleBox = null;
                foreach (FamilyInstance titleBlock in SheetSupport.TitleBlocksOn(doc, sheet))
                {
                    try { titleBox = titleBlock.get_BoundingBox(sheet); } catch (Autodesk.Revit.Exceptions.ApplicationException) { titleBox = null; }
                    if (titleBox != null && titleBox.Max.X - titleBox.Min.X > 1e-6) break;
                    titleBox = null;
                }
                if (titleBox == null) continue;
                List<Viewport> viewports = SheetSupport.ViewportsOn(doc, sheet);
                if (viewports.Count == 0) continue;
                checkedSheets++;
                foreach (Viewport viewport in viewports)
                {
                    Outline box;
                    try { box = viewport.GetBoxOutline(); } catch (Autodesk.Revit.Exceptions.ApplicationException) { continue; }
                    if (box == null) continue;
                    double over = Math.Max(Math.Max(titleBox.Min.X - box.MinimumPoint.X, box.MaximumPoint.X - titleBox.Max.X),
                                           Math.Max(titleBox.Min.Y - box.MinimumPoint.Y, box.MaximumPoint.Y - titleBox.Max.Y));
                    if (over <= limit) continue;
                    total++;
                    if (rows.Count < QaSamples)
                    {
                        rows.Add(new List<object> { sheet.SheetNumber, doc.GetElement(viewport.ViewId)?.Name, viewport.Id.Value, Units.Mm(over) });
                    }
                }
            }
            var result = new Dictionary<string, object>
            {
                ["count"] = total,
                ["sheets_checked"] = checkedSheets,
                ["cols"] = new List<object> { "sheet", "view", "viewport", "overflow_mm" },
                ["rows"] = rows
            };
            if (total > 0) result["next"] = "edit_sheets {\"op\":\"auto_layout\",\"sheet\":\"<sheet>\"} re-packs a sheet and suggests a scale for views that are too large";
            return result;
        }
    }
}
