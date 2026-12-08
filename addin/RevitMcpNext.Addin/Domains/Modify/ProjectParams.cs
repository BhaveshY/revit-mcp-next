using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Autodesk.Revit.ApplicationServices;
using Autodesk.Revit.DB;

namespace RevitMcpNext.Addin
{
    /// <summary>
    /// edit_types add_project_param: a shared project parameter bound to categories. The definition is created in a
    /// temporary shared parameter file; Revit's SharedParametersFilename is always restored to its previous value and the
    /// temporary file deleted, whatever happens. A name already bound (or used by a parameter element) is NAME_TAKEN.
    /// </summary>
    internal static class ProjectParamOps
    {
        private const string TempGroup = "RevitMcpNext";

        [Op("edit_types.add_project_param")]
        public static void AddProjectParam(ChangeContext c)
        {
            Document doc = c.Doc;
            string name = (c.Args.ReqStr("name") ?? string.Empty).Trim();
            if (name.Length == 0) throw OpException.InvalidArgs(c.Args.Field("name"), "is required (the parameter name)");
            if (!NamingUtils.IsValidName(name)) throw OpException.InvalidArgs(c.Args.Field("name"), "'" + name + "' contains characters Revit forbids in parameter names");
            EnsureFreeName(doc, name, c.Args.Field("name"));

            List<string> names = c.Args.Strs("categories");
            if (names.Count == 0) throw OpException.InvalidArgs(c.Args.Field("categories"), "is required (category names to bind to, e.g. [\"Doors\"])");
            Application app = doc.Application;
            CategorySet set = app.Create.NewCategorySet();
            var bound = new List<string>();
            for (int index = 0; index < names.Count; index++)
            {
                Category category = ListArgs.Item(c.Args, "categories", index, (value, field) => Resolve.Category(doc, value, field));
                if (!category.AllowsBoundParameters)
                {
                    throw OpException.InvalidArgs(c.Args.Field("categories") + "[" + index.ToString(CultureInfo.InvariantCulture) + "]",
                        "'" + category.Name + "' does not take project parameters");
                }
                if (set.Insert(category)) bound.Add(FamilyNames.CategoryLabel(category));
            }

            FamilyNames.DataType data = FamilyNames.Data(doc, c.Str("data") ?? "text", c.Args.Field("data"));
            if (data.Spec == null || data.FamilyTypeCategory != null)
            {
                throw OpException.InvalidArgs(c.Args.Field("data"), "family_type parameters exist in families only; use text, length, area, volume, angle, number, integer, yesno, material or url");
            }
            bool typeBinding = c.Args.Enum("kind", "instance", "instance", "type") == "type";
            ForgeTypeId group = c.Has("group") ? FamilyNames.Group(c.Str("group"), c.Args.Field("group")) : GroupTypeId.IdentityData;

            ExternalDefinition definition;
            string previous = app.SharedParametersFilename;
            string temp = Path.Combine(Path.GetTempPath(), "revit-mcp-next-" + Guid.NewGuid().ToString("N") + ".txt");
            File.WriteAllText(temp, string.Empty);
            try
            {
                app.SharedParametersFilename = temp;
                DefinitionFile file = app.OpenSharedParameterFile()
                    ?? throw c.Error(ErrorCodes.RevitRefused, "Revit could not open a temporary shared parameter file.");
                DefinitionGroup definitions = file.Groups.Create(TempGroup);
                var options = new ExternalDefinitionCreationOptions(name, data.Spec) { Visible = true };
                definition = definitions.Definitions.Create(options) as ExternalDefinition
                    ?? throw c.Error(ErrorCodes.RevitRefused, "Revit did not create the parameter definition '" + name + "'.");
                Binding binding = typeBinding ? (Binding)app.Create.NewTypeBinding(set) : app.Create.NewInstanceBinding(set);
                if (!doc.ParameterBindings.Insert(definition, binding, group))
                {
                    throw c.Error(ErrorCodes.RevitRefused, "Revit refused to bind '" + name + "' to " + string.Join(", ", bound) + ".",
                        new Dictionary<string, object> { ["apiMessage"] = "ParameterBindings.Insert returned false" });
                }
            }
            finally
            {
                try { app.SharedParametersFilename = previous ?? string.Empty; } catch (Exception) { /* Keep going: the temp file is removed below. */ }
                try { File.Delete(temp); } catch (Exception) { /* A locked temp file is left to the OS temp cleanup. */ }
            }

            SharedParameterElement element = SharedParameterElement.Lookup(doc, definition.GUID);
            if (element != null)
            {
                c.Created(element);
                c.Output("param", element.Id);
            }
            c.Data(new Dictionary<string, object>
            {
                ["name"] = name,
                ["kind"] = typeBinding ? "type" : "instance",
                ["data"] = data.Word,
                ["group"] = FamilyNames.GroupLabel(group),
                ["categories"] = bound.Cast<object>().ToList(),
                ["guid"] = definition.GUID.ToString(),
                ["id"] = element?.Id.Value
            });
            c.Summary("added " + (typeBinding ? "type" : "instance") + " project parameter '" + name + "' (" + data.Word + ", " + FamilyNames.GroupLabel(group) + ") to " +
                      string.Join(", ", bound));
        }

        private static void EnsureFreeName(Document doc, string name, string param)
        {
            DefinitionBindingMapIterator iterator = doc.ParameterBindings.ForwardIterator();
            while (iterator.MoveNext())
            {
                if (iterator.Key != null && string.Equals(iterator.Key.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    throw new OpException(ErrorCodes.NameTaken, "A project parameter named '" + iterator.Key.Name + "' is already bound in '" + doc.Title + "'.",
                        new Dictionary<string, object> { ["param"] = param, ["value"] = name, ["existing"] = iterator.Key.Name });
                }
            }
            ParameterElement existing = new FilteredElementCollector(doc).OfClass(typeof(ParameterElement)).Cast<ParameterElement>()
                .FirstOrDefault(p => string.Equals(SafeName(p), name, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                throw new OpException(ErrorCodes.NameTaken, "A parameter named '" + SafeName(existing) + "' already exists in '" + doc.Title + "' (id " + existing.Id.Value.ToString(CultureInfo.InvariantCulture) + ").",
                    new Dictionary<string, object> { ["param"] = param, ["value"] = name, ["existing"] = SafeName(existing) });
            }
        }

        private static string SafeName(ParameterElement element)
        {
            try { return element.GetDefinition()?.Name ?? element.Name; } catch (Autodesk.Revit.Exceptions.ApplicationException) { return element.Name; }
        }
    }
}
