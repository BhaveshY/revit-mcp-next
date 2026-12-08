using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;

namespace RevitMcpNext.Addin
{
    /// <summary>
    /// edit_family geometry: add_ref_plane (a named vertical reference plane through start→end in plan) and add_extrusion
    /// (a solid or void extrusion of a closed profile on a horizontal sketch plane at offset, extruded up by height, with an
    /// optional material). Both run in a <see cref="FamilySession"/>, so doc=#n (an open family) and family=&lt;loaded
    /// family&gt; (background edit + reload) work alike.
    /// </summary>
    internal static class FamilyGeometryOps
    {
        [Op("edit_family.add_ref_plane")]
        public static void AddRefPlane(ChangeContext c)
        {
            FamilySession s = FamilySession.Of(c);
            XYZ start = Flat(c.Point("start")), end = Flat(c.Point("end"));
            if (start.DistanceTo(end) < Units.MmToFt(1)) throw OpException.InvalidArgs(c.Args.Field("end"), "must be at least 1 mm from start");
            string name = c.Str("name")?.Trim();
            if (!string.IsNullOrEmpty(name) && !NamingUtils.IsValidName(name))
            {
                throw OpException.InvalidArgs(c.Args.Field("name"), "'" + name + "' contains characters Revit forbids in reference plane names");
            }
            Document fd = s.FamilyDoc;
            if (fd.FamilyCreate == null) throw new OpException(ErrorCodes.FamilyDocRequired, "'" + FamilyLookup.SafeTitle(fd) + "' is not a family document.");
            if (!string.IsNullOrEmpty(name))
            {
                ReferencePlane clash = new FilteredElementCollector(fd).OfClass(typeof(ReferencePlane)).Cast<ReferencePlane>().FirstOrDefault(p => Resolve.Eq(p.Name, name));
                if (clash != null)
                {
                    throw new OpException(ErrorCodes.NameTaken, "Family '" + s.FamilyName + "' already has a reference plane named '" + clash.Name + "'.",
                        new Dictionary<string, object> { ["param"] = c.Args.Field("name"), ["value"] = name });
                }
            }

            ReferencePlane plane = null;
            s.Edit(c, fm =>
            {
                View view = PlanView(fd);
                try
                {
                    plane = fd.FamilyCreate.NewReferencePlane(start, end, XYZ.BasisZ, view);
                    if (plane == null) throw new OpException(ErrorCodes.RevitRefused, "Revit did not create the reference plane in '" + s.FamilyName + "'.");
                    if (!string.IsNullOrEmpty(name)) plane.Name = name;
                }
                catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException || ex is ArgumentException)
                {
                    throw new OpException(ErrorCodes.RevitRefused, "Revit refused the reference plane in '" + s.FamilyName + "': " + ex.Message,
                        new Dictionary<string, object> { ["apiMessage"] = ex.Message });
                }
            });

            if (s.Direct) c.Created(plane.Id);
            c.Output("ref_plane", plane.Id);
            c.Data(new Dictionary<string, object>
            {
                ["id"] = plane.Id.Value,
                ["name"] = plane.Name,
                ["start"] = OutputJson.Point(start),
                ["end"] = OutputJson.Point(end),
                ["family"] = s.FamilyName
            });
            c.Summary("added reference plane " + (string.IsNullOrEmpty(name) ? plane.Id.Value.ToString(CultureInfo.InvariantCulture) : "'" + name + "'") + " to " + s.FamilyName);
        }

        [Op("edit_family.add_extrusion")]
        public static void AddExtrusion(ChangeContext c)
        {
            FamilySession s = FamilySession.Of(c);
            double offset = c.Has("offset") ? c.Mm("offset") : 0;
            double height = c.Mm("height");
            if (Math.Abs(height) < Units.MmToFt(0.5)) throw OpException.InvalidArgs(c.Args.Field("height"), "must not be 0 (mm, the extrusion depth)");
            List<XYZ> points = Profile(c, offset);
            bool solid = c.Bool("solid", true);
            string materialName = c.Str("material")?.Trim();
            if (!solid && !string.IsNullOrEmpty(materialName)) c.Warn(WarningCodes.ParamIgnored, "material applies to solids; voids have no material");
            Document fd = s.FamilyDoc;
            if (fd.FamilyCreate == null) throw new OpException(ErrorCodes.FamilyDocRequired, "'" + FamilyLookup.SafeTitle(fd) + "' is not a family document.");

            Extrusion extrusion = null;
            Material material = null;
            bool materialCreated = false;
            s.Edit(c, fm =>
            {
                var profile = new CurveArrArray();
                profile.Append(Geometry.BuildCurveArray(points, c.Args.Field(c.Has("points") ? "points" : "rect")));
                SketchPlane sketch = SketchPlane.Create(fd, Plane.CreateByNormalAndOrigin(XYZ.BasisZ, new XYZ(0, 0, offset)));
                try
                {
                    extrusion = fd.FamilyCreate.NewExtrusion(solid, profile, sketch, height);
                }
                catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException || ex is ArgumentException)
                {
                    throw new OpException(ErrorCodes.InvalidArgs, "Revit refused the extrusion in '" + s.FamilyName + "': " + ex.Message,
                        new Dictionary<string, object> { ["param"] = c.Args.Field(c.Has("points") ? "points" : "rect"), ["reason"] = ex.Message });
                }
                if (extrusion == null) throw new OpException(ErrorCodes.RevitRefused, "Revit did not create the extrusion in '" + s.FamilyName + "'.");
                if (solid && !string.IsNullOrEmpty(materialName))
                {
                    material = new FilteredElementCollector(fd).OfClass(typeof(Material)).Cast<Material>().FirstOrDefault(m => Resolve.Eq(m.Name, materialName));
                    if (material == null)
                    {
                        material = fd.GetElement(Material.Create(fd, materialName)) as Material;
                        materialCreated = material != null;
                    }
                    Parameter parameter = extrusion.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM);
                    if (material != null && parameter != null && !parameter.IsReadOnly) parameter.Set(material.Id);
                }
            });

            if (s.Direct)
            {
                c.Created(extrusion.Id);
                if (materialCreated) c.Created(material.Id);
            }
            c.Output("extrusion", extrusion.Id);
            var data = new Dictionary<string, object>
            {
                ["id"] = extrusion.Id.Value,
                ["solid"] = solid,
                ["offset"] = Units.Mm(offset),
                ["height"] = Units.Mm(height),
                ["points"] = points.Select(p => (object)new List<object> { Units.Mm(p.X), Units.Mm(p.Y) }).ToList(),
                ["family"] = s.FamilyName
            };
            if (material != null) data["material"] = material.Name + (materialCreated ? " (created)" : string.Empty);
            c.Data(data);
            c.Summary("added " + (solid ? "solid" : "void") + " extrusion (" + points.Count.ToString(CultureInfo.InvariantCulture) + " edges, " +
                      Convert.ToString(Units.Mm(height), CultureInfo.InvariantCulture) + " mm high at " + Convert.ToString(Units.Mm(offset), CultureInfo.InvariantCulture) + " mm) to " +
                      s.FamilyName + (material != null ? ", material " + material.Name : string.Empty));
        }

        // ---------------------------------------------------------------------------------------------------------

        /// <summary>points, or rect [x,y,width,depth] (the broker normally turns rect into points), at z = offset.</summary>
        private static List<XYZ> Profile(ChangeContext c, double z)
        {
            List<XYZ> points;
            if (c.Has("points"))
            {
                points = c.Points("points");
            }
            else if (c.Has("rect"))
            {
                List<object> parts = c.Args.List("rect");
                var values = new double[4];
                if (parts.Count != 4) throw OpException.InvalidArgs(c.Args.Field("rect"), "must be [x,y,width,depth] mm");
                for (int index = 0; index < 4; index++)
                {
                    if (!PayloadReader.TryNumber(parts[index], out double value)) throw OpException.InvalidArgs(c.Args.Field("rect"), "must contain numbers, got " + PayloadReader.Describe(parts[index]));
                    values[index] = Units.MmToFt(value * c.Args.BareLengthToMm);
                }
                if (Math.Abs(values[2]) < 1e-9 || Math.Abs(values[3]) < 1e-9) throw OpException.InvalidArgs(c.Args.Field("rect"), "width and depth must not be 0");
                points = Geometry.Rectangle(Math.Min(values[0], values[0] + values[2]), Math.Min(values[1], values[1] + values[3]),
                    Math.Max(values[0], values[0] + values[2]), Math.Max(values[1], values[1] + values[3]));
            }
            else
            {
                throw OpException.InvalidArgs("points", "give points [[x,y],...] or rect [x,y,width,depth] (the closed profile, mm)");
            }
            List<XYZ> flat = Geometry.NormalizeClosedLoop(points.Select(p => new XYZ(p.X, p.Y, z)).ToList());
            if (flat.Count < 3) throw OpException.InvalidArgs(c.Args.Field(c.Has("points") ? "points" : "rect"), "needs at least 3 distinct points for a closed profile");
            return flat;
        }

        private static XYZ Flat(XYZ point) => new XYZ(point.X, point.Y, 0);

        /// <summary>A plan view of the family document (reference planes are sketched in it), falling back to any non-template view.</summary>
        private static View PlanView(Document fd)
        {
            List<ViewPlan> plans = new FilteredElementCollector(fd).OfClass(typeof(ViewPlan)).Cast<ViewPlan>().Where(v => !v.IsTemplate).ToList();
            return plans.FirstOrDefault(v => v.ViewType == ViewType.FloorPlan)
                ?? plans.FirstOrDefault()
                ?? new FilteredElementCollector(fd).OfClass(typeof(View)).Cast<View>()
                    .FirstOrDefault(v => !v.IsTemplate && v.ViewType != ViewType.ProjectBrowser && v.ViewType != ViewType.SystemBrowser);
        }
    }
}
