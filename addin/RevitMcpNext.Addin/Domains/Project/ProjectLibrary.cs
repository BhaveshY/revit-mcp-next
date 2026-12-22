using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitMcpNext.Addin.Ipc;
using RevitMcpNext.Contracts;

namespace RevitMcpNext.Addin
{
    // One small file per saved model. Never persist an element id, a session handle or executable code.
    internal sealed class ProjectLibrary
    {
        private const int MaxBytes = 65536;
        private readonly string _file;
        internal readonly List<PayloadReader> Tasks;
        private readonly List<PayloadReader> _rules;
        internal readonly string Key;
        internal readonly long Rid;

        internal ProjectLibrary(Document doc)
        {
            Key = McpRuntime.Registry.GetKey(doc);
            Rid = McpRuntime.Registry.GetRid(doc);
            if (doc.IsFamilyDocument || Key.Contains("|unsaved|") || Key.Contains("|detached|"))
                throw OpException.InvalidArgs("doc", "use a saved project for tasks and standards");
            using (var hash = SHA256.Create())
            {
                string id = BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(Key))).Replace("-", "").ToLowerInvariant();
                _file = Path.Combine(McpRuntime.Home.ConfigDir, "projects", id + ".json");
            }
            var data = new Dictionary<string, object>();
            if (File.Exists(_file))
            {
                if (new FileInfo(_file).Length > MaxBytes) throw OpException.InvalidArgs("library", "project library is too large");
                data = JsonWireCodec.DeserializeMap(File.ReadAllText(_file));
                if (!data.ContainsKey("tasks") || !data.ContainsKey("rules")) throw OpException.InvalidArgs("library", "invalid project library");
            }
            var reader = new PayloadReader(data, null);
            Tasks = reader.SubList("tasks");
            _rules = reader.SubList("rules");
            if (Tasks.Count > ProjectRibbon.Capacity || _rules.Count > 20)
                throw OpException.InvalidArgs("library", "too many project entries");
        }

        private Dictionary<string, object> Contents() => new Dictionary<string, object>
        {
            ["tasks"] = Tasks.Select(t => t.Raw).ToList(),
            ["rules"] = _rules.Select(r => r.Raw).ToList()
        };

        [Op("ui.library"), Op("ui.save_task"), Op("ui.remove_task"), Op("ui.run_task"), Op("ui.save_rule"), Op("ui.remove_rule")]
        public static OpResult Library(RequestContext ctx)
        {
            var lib = new ProjectLibrary(ctx.Doc);
            if (ctx.Op == "library") return OpResult.Success(lib.Contents(), $"{lib.Tasks.Count} ribbon tasks, {lib._rules.Count} project rules");
            string name = ctx.Args.ReqStr("name").Trim();
            if (name.Length > 40 || name.Any(char.IsControl)) throw OpException.InvalidArgs("name", "use 1-40 printable characters");
            bool rule = ctx.Op.EndsWith("_rule", StringComparison.Ordinal);
            if (ctx.Op == "run_task") return lib.Run(ctx.App, lib.Task(name));

            // Serialize modifications across Revit processes. Read again under the lock so independent updates survive.
            Directory.CreateDirectory(Path.GetDirectoryName(lib._file));
            using (var guard = new FileStream(lib._file + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                lib = new ProjectLibrary(ctx.Doc);
                var entries = rule ? lib._rules : lib.Tasks;
                int index = entries.FindIndex(e => string.Equals(e.Str("name"), name, StringComparison.OrdinalIgnoreCase));
                bool remove = ctx.Op.StartsWith("remove_", StringComparison.Ordinal);
                OpResult tested = null;
                if (remove)
                {
                    if (index < 0) throw OpException.NotFound("name", rule ? "rule" : "task", name);
                    entries.RemoveAt(index);
                }
                else
                {
                    if (index >= 0 && !ctx.Args.Bool("replace")) throw OpException.InvalidArgs("name", "already saved. Use replace:true to overwrite it");
                    if (index < 0 && entries.Count >= (rule ? 20 : ProjectRibbon.Capacity))
                        throw OpException.InvalidArgs("name", "remove an existing entry first");
                    var item = new Dictionary<string, object> { ["name"] = name };
                    if (rule)
                    {
                        var input = ctx.Args.Sub("rule") ?? throw OpException.InvalidArgs("rule", "provide a rule");
                        ValidateRule(ctx.Doc, input);
                        item["rule"] = input.Raw;
                    }
                    else item["steps"] = ctx.Args.SubList("steps").Select(s => s.Raw).ToList();
                    var entry = new PayloadReader(item, null);
                    if (index < 0) entries.Add(entry);
                    else entries[index] = entry;
                    if (!rule) tested = lib.Run(ctx.App, entry);
                }
                string text = JsonWireCodec.Serialize(lib.Contents());
                if (Encoding.UTF8.GetByteCount(text) > MaxBytes) throw OpException.InvalidArgs("library", "project library exceeds 64 KiB");
                if (!AtomicFile.WriteAllText(lib._file, text, out string error)) throw new IOException(error);
                ProjectRibbon.Refresh(ctx.Doc);
                return OpResult.Success(tested?.Data ?? lib.Contents(), (remove ? "Removed " : "Saved ") + name +
                    (tested == null ? "" : ". " + tested.Summary));
            }
        }

        internal PayloadReader Task(string name) =>
            Tasks.FirstOrDefault(e => string.Equals(e.Str("name"), name, StringComparison.OrdinalIgnoreCase))
            ?? throw OpException.NotFound("name", "task", name, Tasks.Select(t => t.Str("name")));

        private static void Only(PayloadReader item, params string[] allowed)
        {
            foreach (string key in item.Raw.Keys)
                if (!allowed.Contains(key)) throw OpException.InvalidArgs(item.Field(key), "allowed fields are " + string.Join(", ", allowed));
        }

        internal OpResult Run(UIApplication app, PayloadReader task)
        {
            var doc = app.ActiveUIDocument?.Document;
            if (doc == null || McpRuntime.Registry.GetRid(doc) != Rid || McpRuntime.Registry.GetKey(doc) != Key)
                throw OpException.InvalidArgs("doc", "activate the original project first");
            var steps = task.SubList("steps");
            if (steps.Count < 1 || steps.Count > 4) throw OpException.InvalidArgs("steps", "provide 1-4 checks or searches");
            var summaries = new List<string>();
            foreach (var step in steps)
            {
                string op;
                var args = new Dictionary<string, object>();
                if (step.Has("check"))
                {
                    Only(step, "check");
                    string check = step.ReqStr("check");
                    if (!new[] { "design_qa", "standards", "stats", "warnings", "readiness" }.Contains(check))
                        throw OpException.InvalidArgs("steps.check", "use design_qa, standards, stats, warnings or readiness");
                    op = "check_model." + check;
                }
                else
                {
                    Only(step, "category", "level", "where");
                    if (step.Strs("category").Count == 0) throw OpException.InvalidArgs("steps.category", "provide a category");
                    args["category"] = step.Strs("category");
                    if (step.Has("level")) args["level"] = step.ReqStr("level");
                    if (step.Has("where")) args["where"] = step.Strs("where");
                    args["count_only"] = true;
                    op = "find_elements";
                }
                var meta = McpRuntime.Ops.GetMeta(op);
                if (meta == null || !meta.Inproc || meta.Kind != "read") throw OpException.InvalidArgs("steps", "read-only tasks only");
                var response = RevitMcpInProcessBridge.Execute(app, new BridgeRequest
                {
                    Op = op, Args = args, ClientKey = "project-task", Doc = new DocRef { Key = Key, Rid = Rid }
                });
                if (!response.Ok) throw new OpException(response.Code, response.Message, response.Details);
                if (response.Partial != null || response.Warnings?.Any(w => w.Code == WarningCodes.PartialResult) == true)
                    throw new OpException(ErrorCodes.RevitBusy, "Incomplete check. Narrow the task and try again.");
                summaries.Add(response.Summary);
            }
            return OpResult.Success(new Dictionary<string, object> { ["name"] = task.Str("name"), ["results"] = summaries },
                string.Join(" / ", summaries));
        }

        private static Category ValidateRule(Document doc, PayloadReader rule)
        {
            Only(rule, "category", "param", "test", "value");
            string test = rule.ReqStr("test");
            if (!new[] { "required", "prefix", "suffix", "contains", "equals" }.Contains(test))
                throw OpException.InvalidArgs("rule.test", "use required, prefix, suffix, contains or equals");
            if (test == "required" && rule.Has("value")) throw OpException.InvalidArgs("rule.value", "omit value for required");
            if (rule.ReqStr("param").Length > 120 || (test != "required" && rule.ReqStr("value").Length > 120))
                throw OpException.InvalidArgs("rule", "use up to 120 characters per parameter or value");
            return Resolve.Category(doc, rule.ReqStr("category"), "rule.category");
        }

        private static bool Matches(string actual, string test, string value)
        {
            if (string.IsNullOrWhiteSpace(actual)) return false;
            const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
            switch (test)
            {
                case "required": return true;
                case "prefix": return actual.StartsWith(value, comparison);
                case "suffix": return actual.EndsWith(value, comparison);
                case "contains": return actual.IndexOf(value, comparison) >= 0;
                default: return actual.Equals(value, comparison);
            }
        }

        [Op("check_model.standards")]
        public static OpResult Check(RequestContext ctx)
        {
            var lib = new ProjectLibrary(ctx.Doc);
            var results = new List<object>();
            int issues = 0;
            foreach (var entry in lib._rules)
            {
                var rule = entry.Sub("rule") ?? throw OpException.InvalidArgs("rule", "missing saved rule");
                var category = ValidateRule(ctx.Doc, rule);
                string param = rule.ReqStr("param"), test = rule.ReqStr("test"), expected = rule.Str("value");
                int scanned = 0, count = 0;
                var rows = new List<object>();
                var lookup = new ParamValues.QueryLookup();
                using (var collector = new FilteredElementCollector(ctx.Doc))
                foreach (var element in collector.OfCategoryId(category.Id).WhereElementIsNotElementType())
                {
                    if ((scanned++ & 63) == 0 && ctx.ShouldYieldNow())
                        throw new OpException(ErrorCodes.RequestCancelled, "Standards check stopped before completion.");
                    Parameter p = lookup.Get(element, param);
                    string actual = p != null && p.HasValue ? ParamValues.Display(p) : null;
                    if (Matches(actual, test, expected)) continue;
                    count++;
                    if (rows.Count < 20) rows.Add(new object[] { element.Id.Value, actual?.Length > 120 ? actual.Substring(0, 120) : actual });
                }
                issues += count;
                results.Add(new Dictionary<string, object>
                {
                    ["name"] = entry.Str("name"), ["rule"] = rule.Raw, ["checked"] = scanned, ["count"] = count,
                    ["cols"] = new[] { "id", "actual" }, ["rows"] = rows
                });
            }
            return OpResult.Success(new Dictionary<string, object> { ["total_issues"] = issues, ["rules"] = results },
                $"{issues} violations across {results.Count} project rules");
        }
    }
}
