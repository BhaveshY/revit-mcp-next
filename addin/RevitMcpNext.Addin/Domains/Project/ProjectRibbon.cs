using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;
using RevitMcpNext.Addin.Diagnostics;

namespace RevitMcpNext.Addin
{
    internal static class ProjectRibbon
    {
        internal const int Capacity = 4;
        private const string Panel = "Revit MCP Next";
        private static readonly List<PushButton> Buttons = new List<PushButton>();
        private static readonly Type[] Commands = { typeof(ProjectTask1), typeof(ProjectTask2), typeof(ProjectTask3), typeof(ProjectTask4) };
        private static string _key;
        private static long _rid;

        internal static void Install(UIControlledApplication app)
        {
            var panel = app.CreateRibbonPanel(Panel);
            for (int i = 0; i < Capacity; i++)
            {
                var type = Commands[i];
                var button = (PushButton)panel.AddItem(new PushButtonData("RevitMcpTask" + i, "Saved tasks", type.Assembly.Location, type.FullName));
                button.Enabled = false;
                button.Visible = i == 0;
                button.ToolTip = "Save a task with ui save_task to run it here without a chat.";
                Buttons.Add(button);
            }
            app.ViewActivated += Activated;
        }

        internal static void Detach(UIControlledApplication app)
        {
            app.ViewActivated -= Activated;
            Buttons.Clear();
        }

        private static void Activated(object sender, ViewActivatedEventArgs args) => Refresh(args.Document);

        internal static void Refresh(Document doc)
        {
            _key = null;
            try
            {
                ProjectLibrary library = null;
                if (doc != null && !doc.IsFamilyDocument && !string.IsNullOrEmpty(doc.PathName))
                    library = new ProjectLibrary(doc);
                for (int i = 0; i < Buttons.Count; i++)
                {
                    var item = library?.Tasks.ElementAtOrDefault(i);
                    var button = Buttons[i];
                    button.Visible = i == 0 || item != null;
                    button.Enabled = item != null;
                    button.ItemText = item?.ReqStr("name") ?? "Saved tasks";
                    button.ToolTip = item == null ? "Save a task with ui save_task to run it here without a chat."
                        : "Run the saved checks in " + doc.Title + ". No model changes.";
                }
                _rid = library?.Rid ?? 0;
                _key = library?.Key;
            }
            catch (Exception ex) { DiagnosticsLogger.Error("ribbon", "Could not refresh project tasks.", ex); }
        }

        // Re-read the active document and file on every invocation, even after a Save As or a project switch.
        internal static OpResult Run(UIApplication app, int index)
        {
            var doc = app.ActiveUIDocument?.Document ?? throw OpException.InvalidArgs("doc", "activate a project first");
            var lib = new ProjectLibrary(doc);
            var task = lib.Tasks.ElementAtOrDefault(index);
            if (lib.Key != _key || lib.Rid != _rid || task == null || Buttons[index].ItemText != task.Str("name"))
            {
                Refresh(doc);
                throw OpException.InvalidArgs("name", "project tasks changed. Choose a task again");
            }
            return lib.Run(app, task);
        }

        [Op("test.ribbon", Kind = "read", Scope = "project", Idle = false)]
        public static OpResult Inspect(RequestContext ctx)
        {
            var panel = ctx.App.GetRibbonPanels().Single(p => p.Name == Panel);
            var items = panel.GetItems().OfType<PushButton>().Where(b => b.Visible && b.Enabled).ToList();
            var data = new Dictionary<string, object> { ["buttons"] = items.Select(b => b.ItemText).ToList() };
            if (ctx.Args.Has("name"))
            {
                var button = items.Single(b => b.ItemText == ctx.Args.Str("name"));
                var type = Commands.Single(t => t.FullName == button.ClassName && t.Assembly.Location == button.AssemblyName);
                var command = (ProjectTaskCommand)Activator.CreateInstance(type);
                data["run"] = command.Run(ctx.App).Data;
            }
            return OpResult.Success(data, "Project ribbon");
        }
    }

    public abstract class ProjectTaskCommand : IExternalCommand
    {
        protected abstract int Index { get; }
        internal OpResult Run(UIApplication app) => ProjectRibbon.Run(app, Index);

        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            try
            {
                var app = commandData.Application;
                var result = Run(app);
                var data = (Dictionary<string, object>)result.Data;
                var dialog = new TaskDialog("Revit MCP Next")
                {
                    MainInstruction = data["name"] + " · " + app.ActiveUIDocument.Document.Title,
                    MainContent = string.Join(Environment.NewLine + Environment.NewLine, (List<string>)data["results"])
                };
                dialog.Show();
                return Result.Succeeded;
            }
            catch (Exception ex) { message = ex.Message; return Result.Failed; }
        }
    }

    [Transaction(TransactionMode.ReadOnly)] public sealed class ProjectTask1 : ProjectTaskCommand { protected override int Index => 0; }
    [Transaction(TransactionMode.ReadOnly)] public sealed class ProjectTask2 : ProjectTaskCommand { protected override int Index => 1; }
    [Transaction(TransactionMode.ReadOnly)] public sealed class ProjectTask3 : ProjectTaskCommand { protected override int Index => 2; }
    [Transaction(TransactionMode.ReadOnly)] public sealed class ProjectTask4 : ProjectTaskCommand { protected override int Index => 3; }
}
