using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;

namespace RevitMcpNext.Addin
{
    /// <summary>
    /// edit_sheets auto_layout: places the given views/schedules (if any) and packs every viewport and schedule on the
    /// sheet in rows (shelf packing, tallest first) inside the titleblock's printable area, centred, with fixed gaps.
    /// A viewport larger than the printable area is still placed (alone in its row) and reported with a suggested scale.
    /// </summary>
    internal static class AutoLayoutOps
    {
        private const double MarginMm = 25;
        private const double BandMm = 120;
        private const double BandMinWidthMm = 400;
        private const double GapMm = 20;
        private static readonly int[] StandardScales = { 1, 2, 5, 10, 20, 25, 50, 100, 200, 250, 500, 1000, 1250, 2000, 2500, 5000, 10000 };

        private sealed class Item
        {
            public Element Placement;
            public string Name;
            public string Kind;
            public int Scale;
            /// <summary>Current extent on the sheet (feet).</summary>
            public double MinX, MinY, MaxX, MaxY;
            public double Width => MaxX - MinX;
            public double Height => MaxY - MinY;
            public bool Fits = true;
            public bool TooLarge;
            public double TargetX, TargetY;
        }

        [Op("edit_sheets.auto_layout")]
        public static void AutoLayout(ChangeContext c)
        {
            Document doc = c.Doc;
            ViewSheet sheet = SheetSupport.Sheet(c);
            double[] area = PrintableArea(doc, sheet, out string areaSource);

            var placed = new List<object>();
            var skipped = new List<List<object>>();
            if (c.Has("views")) PlaceViews(c, doc, sheet, placed, skipped);
            c.EnsureRegenerated();

            List<Item> allItems = Items(doc, sheet);
            if (allItems.Count == 0)
            {
                throw OpException.InvalidArgs("views", "sheet " + SheetSupport.Label(sheet) + " has no viewports or schedules to arrange; give views to place",
                    new Dictionary<string, object> { ["op"] = "auto_layout", ["sheet"] = sheet.SheetNumber, ["views"] = new List<object> { "Level 1" } });
            }

            List<Item> pinned = allItems.Where(i => i.Placement.Pinned).ToList();
            List<Item> items = allItems.Where(i => !i.Placement.Pinned).ToList();
            double[] packArea = (double[])area.Clone();
            foreach (Item p in pinned)
            {
                skipped.Add(ModifySupport.Skip(p.Placement.Id, "'" + p.Name + "' is pinned (kept in place)"));
                packArea = ReserveObstacle(packArea, p);
            }

            double packW = packArea[2] - packArea[0], packH = packArea[3] - packArea[1];
            double blockHeight = items.Count > 0 ? Pack(items, packArea) : 0;
            var table = new TableBuilder(new[] { "view", "kind", "center_mm", "size_mm", "fits" });
            int moved = 0;
            foreach (Item item in items)
            {
                if (Move(c, item)) moved++;
                table.Add(item.Name, item.Kind, new List<object> { Units.Mm(item.TargetX), Units.Mm(item.TargetY) }, new List<object> { Units.Mm(item.Width), Units.Mm(item.Height) }, item.Fits);
                if (item.TooLarge) WarnTooBig(c, item, packW, packH);
            }
            if (items.Count > 0 && blockHeight > packH + 1e-6 && items.Any(i => !i.TooLarge && !i.Fits))
            {
                c.Warn(WarningCodes.PartialResult,
                    "packed rows need " + Math.Round(Units.FtToMm(blockHeight)).ToString(CultureInfo.InvariantCulture) + " mm height on the sheet (available height " +
                    Math.Round(Units.FtToMm(packH)).ToString(CultureInfo.InvariantCulture) + " mm); split views onto another sheet, use a smaller scale or use a larger titleblock",
                    items.Where(i => !i.TooLarge && !i.Fits).Select(i => i.Placement.Id));
            }

            var data = new Dictionary<string, object>
            {
                ["sheet"] = SheetSupport.SheetData(sheet),
                ["printable_mm"] = new List<object> { Units.Mm(area[0]), Units.Mm(area[1]), Units.Mm(area[2]), Units.Mm(area[3]) },
                ["printable_from"] = areaSource,
                ["arranged"] = table.ToWire()
            };
            if (placed.Count > 0) data["placed"] = placed;
            ModifySupport.ReportSkipped(c, data, skipped, "arranged");
            c.Data(data);
            int tooBig = items.Count(i => !i.Fits);
            c.Summary("arranged " + ModifySupport.Count(items.Count, "view") + " on sheet " + SheetSupport.Label(sheet) +
                      (placed.Count > 0 ? " (" + placed.Count.ToString(CultureInfo.InvariantCulture) + " newly placed)" : string.Empty) +
                      (pinned.Count > 0 ? "; " + ModifySupport.Count(pinned.Count, "pinned item") + " kept in place" : string.Empty) +
                      (tooBig > 0 ? "; " + ModifySupport.Count(tooBig, "view") + " did not fit" : string.Empty) +
                      (moved == 0 ? "; nothing needed to move" : string.Empty));
        }

        // ---------------------------------------------------------------------------------------------------------

        /// <summary>[x0,y0,x1,y1] feet: the titleblock box (else the sheet outline) inset by the margins.</summary>
        private static double[] PrintableArea(Document doc, ViewSheet sheet, out string source)
        {
            double[] box = null;
            source = "titleblock";
            foreach (FamilyInstance titleBlock in SheetSupport.TitleBlocksOn(doc, sheet))
            {
                BoundingBoxXYZ b = null;
                try { b = titleBlock.get_BoundingBox(sheet); } catch (Autodesk.Revit.Exceptions.ApplicationException) { }
                if (b != null && b.Max.X - b.Min.X > 1e-6) { box = new[] { b.Min.X, b.Min.Y, b.Max.X, b.Max.Y }; break; }
            }
            if (box == null)
            {
                source = "sheet outline";
                try
                {
                    BoundingBoxUV outline = sheet.Outline;
                    if (outline != null && outline.Max.U - outline.Min.U > 1e-6) box = new[] { outline.Min.U, outline.Min.V, outline.Max.U, outline.Max.V };
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException)
                {
                    // Empty sheet without an outline.
                }
            }
            if (box == null)
            {
                throw OpException.InvalidArgs("sheet", "sheet " + SheetSupport.Label(sheet) + " has no titleblock and no outline to lay views out in; set one with set_titleblock first",
                    new Dictionary<string, object> { ["op"] = "set_titleblock", ["sheet"] = sheet.SheetNumber, ["titleblock"] = "<titleblock type>" });
            }
            double margin = Units.MmToFt(MarginMm);
            double right = Units.FtToMm(box[2] - box[0]) > BandMinWidthMm ? Units.MmToFt(BandMm) : margin;
            double[] area = { box[0] + margin, box[1] + margin, box[2] - right, box[3] - margin };
            if (area[2] - area[0] < Units.MmToFt(20) || area[3] - area[1] < Units.MmToFt(20)) area = box;
            return area;
        }

        private static void PlaceViews(ChangeContext c, Document doc, ViewSheet sheet, List<object> placed, List<List<object>> skipped)
        {
            List<string> names = c.Args.Strs("views");
            XYZ center = SheetSupport.SheetCenter(doc, sheet);
            for (int index = 0; index < names.Count; index++)
            {
                View view = ListArgs.Item(c.Args, "views", index, (value, field) => Resolve.View(doc, value, field, c.Ctx.UiDoc));
                if (view is ViewSheet || view.IsTemplate)
                {
                    skipped.Add(ModifySupport.Skip(view.Id, "'" + view.Name + "' is a " + (view.IsTemplate ? "view template" : "sheet")));
                    continue;
                }
                if (view is ViewSchedule schedule)
                {
                    if (SheetSupport.SchedulesOn(doc, sheet).Any(s => s.ScheduleId == schedule.Id)) continue;
                    ScheduleSheetInstance instance;
                    try { instance = ScheduleSheetInstance.Create(doc, sheet.Id, schedule.Id, center); }
                    catch (Autodesk.Revit.Exceptions.ApplicationException ex)
                    {
                        skipped.Add(ModifySupport.Skip(schedule.Id, "'" + schedule.Name + "': " + ex.Message));
                        continue;
                    }
                    if (instance == null) { skipped.Add(ModifySupport.Skip(schedule.Id, "Revit did not place '" + schedule.Name + "'")); continue; }
                    c.Created(instance);
                    placed.Add(schedule.Name);
                    continue;
                }
                if (SheetSupport.ViewportsOn(doc, sheet).Any(v => v.ViewId == view.Id)) continue;
                // Legends can appear on multiple sheets in Revit.
                if (view.ViewType != ViewType.Legend)
                {
                    ViewSheet other = SheetSupport.SheetShowing(doc, view);
                    if (other != null)
                    {
                        skipped.Add(ModifySupport.Skip(view.Id, "'" + view.Name + "' is already on sheet " + SheetSupport.Label(other) + " (duplicate it with edit_views)"));
                        continue;
                    }
                }
                if (!Viewport.CanAddViewToSheet(doc, sheet.Id, view.Id))
                {
                    skipped.Add(ModifySupport.Skip(view.Id, "Revit cannot place '" + view.Name + "' (" + view.ViewType + ") on a sheet"));
                    continue;
                }
                Viewport viewport;
                try { viewport = Viewport.Create(doc, sheet.Id, view.Id, center); }
                catch (Autodesk.Revit.Exceptions.ApplicationException ex)
                {
                    skipped.Add(ModifySupport.Skip(view.Id, "'" + view.Name + "': " + ex.Message));
                    continue;
                }
                if (viewport == null) { skipped.Add(ModifySupport.Skip(view.Id, "Revit did not place '" + view.Name + "'")); continue; }
                c.Created(viewport);
                placed.Add(view.Name);
            }
        }

        private static List<Item> Items(Document doc, ViewSheet sheet)
        {
            var items = new List<Item>();
            foreach (Viewport viewport in SheetSupport.ViewportsOn(doc, sheet))
            {
                View view = doc.GetElement(viewport.ViewId) as View;
                Outline box;
                try { box = viewport.GetBoxOutline(); } catch (Autodesk.Revit.Exceptions.ApplicationException) { continue; }
                if (box == null) continue;
                var item = new Item
                {
                    Placement = viewport,
                    Name = view?.Name ?? viewport.Id.Value.ToString(CultureInfo.InvariantCulture),
                    Kind = view?.ViewType == ViewType.Legend ? "legend" : "view",
                    Scale = SafeScale(view),
                    MinX = box.MinimumPoint.X, MinY = box.MinimumPoint.Y, MaxX = box.MaximumPoint.X, MaxY = box.MaximumPoint.Y
                };
                try
                {
                    Outline label = viewport.GetLabelOutline();
                    if (label != null && label.MaximumPoint.X - label.MinimumPoint.X > 1e-6)
                    {
                        item.MinX = Math.Min(item.MinX, label.MinimumPoint.X);
                        item.MinY = Math.Min(item.MinY, label.MinimumPoint.Y);
                        item.MaxX = Math.Max(item.MaxX, label.MaximumPoint.X);
                        item.MaxY = Math.Max(item.MaxY, label.MaximumPoint.Y);
                    }
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException)
                {
                    // No title shown.
                }
                items.Add(item);
            }
            foreach (ScheduleSheetInstance instance in SheetSupport.SchedulesOn(doc, sheet))
            {
                if (SafeRevisionSchedule(instance)) continue;
                BoundingBoxXYZ box = null;
                try { box = instance.get_BoundingBox(sheet); } catch (Autodesk.Revit.Exceptions.ApplicationException) { }
                if (box == null || box.Max.X - box.Min.X < 1e-6) continue;
                items.Add(new Item
                {
                    Placement = instance,
                    Name = doc.GetElement(instance.ScheduleId)?.Name ?? instance.Id.Value.ToString(CultureInfo.InvariantCulture),
                    Kind = "schedule",
                    MinX = box.Min.X, MinY = box.Min.Y, MaxX = box.Max.X, MaxY = box.Max.Y
                });
            }
            return items;
        }

        /// <summary>Shelf packing: tallest first, rows left to right, rows top down; each row and the block centred. Returns total block height (feet).</summary>
        private static double Pack(List<Item> items, double[] area)
        {
            double gap = Units.MmToFt(GapMm);
            double areaW = area[2] - area[0], areaH = area[3] - area[1];
            foreach (Item item in items) item.TooLarge = item.Width > areaW + 1e-9 || item.Height > areaH + 1e-9;
            List<Item> order = items.OrderByDescending(i => i.Height).ThenByDescending(i => i.Width).ToList();

            var rows = new List<List<Item>>();
            var current = new List<Item>();
            double rowWidth = 0;
            foreach (Item item in order)
            {
                double needed = current.Count == 0 ? item.Width : rowWidth + gap + item.Width;
                if (current.Count > 0 && needed > areaW)
                {
                    rows.Add(current);
                    current = new List<Item>();
                    needed = item.Width;
                }
                current.Add(item);
                rowWidth = needed;
            }
            if (current.Count > 0) rows.Add(current);

            double blockHeight = rows.Sum(r => r.Max(i => i.Height)) + gap * (rows.Count - 1);
            double top = area[3] - Math.Max(0, (areaH - blockHeight) / 2.0);
            if (blockHeight > areaH) top = area[3];
            foreach (List<Item> row in rows)
            {
                double height = row.Max(i => i.Height);
                double width = row.Sum(i => i.Width) + gap * (row.Count - 1);
                double x = area[0] + Math.Max(0, (areaW - width) / 2.0);
                foreach (Item item in row)
                {
                    item.TargetX = x + item.Width / 2.0;
                    item.TargetY = top - height / 2.0;
                    item.Fits = !item.TooLarge &&
                                item.TargetX - item.Width / 2.0 >= area[0] - 1e-6 &&
                                item.TargetX + item.Width / 2.0 <= area[2] + 1e-6 &&
                                item.TargetY - item.Height / 2.0 >= area[1] - 1e-6 &&
                                item.TargetY + item.Height / 2.0 <= area[3] + 1e-6;
                    x += item.Width + gap;
                }
                top -= height + gap;
            }
            return blockHeight;
        }

        /// <summary>Moves the placement so its extent centre lands on the target; true when it moved.</summary>
        private static bool Move(ChangeContext c, Item item)
        {
            XYZ delta = new XYZ(item.TargetX - (item.MinX + item.MaxX) / 2.0, item.TargetY - (item.MinY + item.MaxY) / 2.0, 0);
            if (delta.GetLength() < Units.MmToFt(0.5)) return false;
            if (item.Placement is Viewport viewport)
            {
                XYZ before = viewport.GetBoxCenter();
                viewport.SetBoxCenter(before + delta);
                c.Modified(viewport, "center", SheetSupport.Point2(before));
            }
            else if (item.Placement is ScheduleSheetInstance instance)
            {
                XYZ before = instance.Point;
                instance.Point = before + delta;
                c.Modified(instance, "center", SheetSupport.Point2(before));
            }
            return true;
        }

        private static void WarnTooBig(ChangeContext c, Item item, double areaW, double areaH)
        {
            double ratio = Math.Max(item.Width / areaW, item.Height / areaH);
            string text = "'" + item.Name + "' is " + Size(item.Width, item.Height) + " on the sheet but the printable area is " + Size(areaW, areaH);
            if (item.Scale > 0)
            {
                double wanted = item.Scale * Math.Ceiling(ratio * 100) / 100.0;
                int suggested = StandardScales.FirstOrDefault(s => s >= wanted);
                if (suggested == 0) suggested = (int)Math.Ceiling(wanted);
                text += "; try scale 1:" + suggested.ToString(CultureInfo.InvariantCulture) + " (now 1:" + item.Scale.ToString(CultureInfo.InvariantCulture) +
                        ", edit_views op=set scale=" + suggested.ToString(CultureInfo.InvariantCulture) + ") or a larger titleblock";
            }
            else
            {
                text += "; split the schedule or use a larger titleblock";
            }
            c.Warn(WarningCodes.PartialResult, text, new[] { item.Placement.Id });
        }

        /// <summary>Shrinks <paramref name="area"/> to the largest sub-rectangle that avoids a pinned item (with gap clearance).</summary>
        private static double[] ReserveObstacle(double[] area, Item obstacle)
        {
            double gap = Units.MmToFt(GapMm);
            double ox0 = obstacle.MinX - gap, oy0 = obstacle.MinY - gap, ox1 = obstacle.MaxX + gap, oy1 = obstacle.MaxY + gap;
            if (ox1 <= area[0] || ox0 >= area[2] || oy1 <= area[1] || oy0 >= area[3]) return area;
            double[][] candidates =
            {
                new[] { area[0], area[1], Math.Min(area[2], ox0), area[3] },
                new[] { Math.Max(area[0], ox1), area[1], area[2], area[3] },
                new[] { area[0], area[1], area[2], Math.Min(area[3], oy0) },
                new[] { area[0], Math.Max(area[1], oy1), area[2], area[3] },
            };
            double[] best = area;
            double bestArea = 0;
            foreach (double[] box in candidates)
            {
                double w = box[2] - box[0], h = box[3] - box[1];
                if (w > Units.MmToFt(20) && h > Units.MmToFt(20) && w * h > bestArea)
                {
                    bestArea = w * h;
                    best = box;
                }
            }
            return best;
        }

        private static string Size(double w, double h)
        {
            return Math.Round(Units.FtToMm(w)).ToString(CultureInfo.InvariantCulture) + " x " + Math.Round(Units.FtToMm(h)).ToString(CultureInfo.InvariantCulture) + " mm";
        }

        private static int SafeScale(View view)
        {
            try { return view?.Scale ?? 0; } catch (Autodesk.Revit.Exceptions.ApplicationException) { return 0; }
        }

        private static bool SafeRevisionSchedule(ScheduleSheetInstance instance)
        {
            try { return instance.IsTitleblockRevisionSchedule; } catch (Autodesk.Revit.Exceptions.ApplicationException) { return false; }
        }
    }
}
