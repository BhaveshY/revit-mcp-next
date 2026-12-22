import { rawAddin, requireTestOps } from "./R5-busy.mjs";
import { makeCaller } from "../lib/call.mjs";

export default {
  id: "S79",
  title: "Project rules, ribbon commands and interactive results across project changes",
  profiles: ["quick", "full"],
  years: "each",
  apps: true,
  async run(t) {
    const addin = rawAddin(t);
    await requireTestOps(t, addin);
    const { path } = await t.newProject("TasksA");
    t.setTargetPath(path);
    const ui = (op, args = {}) => t.call("ui", { op, ...args });
    const check = () => t.call("check_model", { check: "standards" });
    const name = "Wall review";
    const rule = { category: "Walls", param: "Comments", test: "prefix", value: "QA-" };
    const steps = [{ check: "standards" }, { category: ["Walls"], where: ["Comments empty"] }, { check: "design_qa" }];
    const ribbon = async (args = {}) => {
      const r = await addin.call("test.ribbon", args);
      t.assert(r.ok, "ribbon registration and invocation: " + r.message);
      return r.data;
    };
    const wall = await t.call("create_elements", { op: "wall", level: "Level 1", points: [[0, 0], [6000, 0]] });
    const id = String(wall.json.created[0]);
    const search = () => t.call("find_elements", { category: ["Walls"], fields: ["Comments"] });
    await t.step("save a real multi-check task and a project rule", async () => {
      await ui("save_rule", { name: "Comments", rule });
      await t.expectError("ui", { op: "save_task", name, steps: [{ op: "delete", ids: [id] }] }, "INVALID_ARGS");
      await ui("save_task", { name, steps });
      await t.expectError("ui", { op: "save_task", name, steps }, "INVALID_ARGS");
      const status = await t.call("status", {});
      t.assertEq(status.json.project.rules[0].rule.value, "QA-", "visible at startup");
      const buttons = await ribbon({ name });
      t.assertDeepEqual(buttons.buttons, [name], "ribbon matches");
      t.assertEq(buttons.run.results.length, 3, "three in-process steps");
      t.assertMatch(buttons.run.results[0], /^1 violation/, "one violation");
      t.assertMatch(buttons.run.results[1], /^1 element/, "the saved search initially matches");
      t.assertEq((await check()).raw._meta?.revit?.rows[0].id, id, "rule result links to wall");
    });
    let target;
    await t.step("MCP App resource, selection, zoom, preview, confirm and readback", async () => {
      const { tools } = await t.session.client.listTools();
      const uri = tools.find(x => x.name === "find_elements")._meta.ui.resourceUri;
      const view = (await t.session.client.readResource({ uri })).contents[0];
      t.assertEq(view.mimeType, "text/html;profile=mcp-app", "app MIME");
      t.assertMatch(view.text, /ui\/notifications\/tool-result/, "app receives results");
      const card = (await search()).raw._meta.revit;
      t.assertEq(card.rows[0].id, id, "card exposes the actual id");
      target = { doc: card.doc, card: card.card, ids: [id] };
      const textOnly = await t.connect();
      try {
        const other = makeCaller({ session: textOnly, year: t.year });
        const text = await other("find_elements", { doc: path, category: ["Walls"] });
        t.assert(!text.raw._meta?.revit && text.json.total === 1, "plain clients keep compact output");
        await other.expectError("ui", { op: "select", ...target, doc: path }, "INVALID_ARGS");
      } finally { await textOnly.close(); }
      await t.expectError("ui", { op: "select", ...target, ids: ["1"] }, "INVALID_ARGS");
      const selected = await ui("select", { ...target, zoom: true });
      t.assertEq(selected.json.selected, 1, "one selected");
      const selection = await t.call("find_elements", { from: "selection" });
      t.assertEq(selection.raw._meta.revit.rows[0].id, id, "selection verified");
      const edit = { ...target, values: { Comments: "QA-Checked" } };
      await t.expectError("set_parameters", edit, "INVALID_ARGS");
      const preview = await t.call("set_parameters", { ...edit, preview: true });
      t.assert(preview.raw._meta?.plan && preview.raw._meta.plan === preview.json.confirm, "app has preview token");
      t.assertEq((await check()).json.total_issues, 1, "preview did not write");
      await t.call("set_parameters", { confirm: preview.raw._meta.plan });
      t.assertMatch((await search()).jsonText, /QA-Checked/, "parameter read back");
      t.assertEq((await check()).json.total_issues, 0, "rule passes");
      t.assertMatch((await ui("run_task", { name })).json.results[0], /^0 violation/, "repeat runs on fresh data");
      t.assertMatch((await ribbon({ name })).run.results[1], /^0 elements/, "the button reruns the saved search");
      await t.expectError("ui", { op: "select", ...target }, "INVALID_ARGS");
    });
    await t.step("project switch, reopen, stale result rejection and removal", async () => {
      await t.call("manage_document", { op: "save" });
      const old = (await search()).raw._meta.revit;
      const pending = await t.call("set_parameters", {
        doc: old.doc, card: old.card, ids: [id], values: { Comments: "Stale edit" }, preview: true,
      });
      const other = await t.newProject("TasksB");
      t.setTargetPath(other.path);
      t.assertEq((await ui("library")).json.tasks.length, 0, "other project has no tasks");
      t.assertEq((await check()).json.rules.length, 0, "other project has no rules");
      t.assertEq((await ribbon()).buttons.length, 0, "old buttons hidden");
      await t.call("manage_document", { op: "close", doc: "TasksA" });
      await t.call("manage_document", { op: "open", path, activate: true });
      t.setTargetPath(path);
      await t.expectError("ui", { op: "select", ...target, card: old.card, doc: old.doc }, "INVALID_ARGS");
      await t.expectError("set_parameters", { confirm: pending.json.confirm }, "INVALID_ARGS");
      t.assertMatch((await search()).jsonText, /QA-Checked/, "the stale confirmation wrote nothing");
      t.assertMatch((await ribbon({ name })).run.results[0], /^0 violation/, "saved task and rules survived reopen");
      t.assertEq((await check()).json.rules.length, 1, "rule persists");
      await ui("save_rule", { name: "Comments", replace: true, rule: { ...rule, test: "equals", value: "different" } });
      t.assertEq((await check()).json.total_issues, 1, "replacing a rule changes the audit");
      await ui("remove_task", { name });
      await ui("remove_rule", { name: "Comments" });
      t.assertEq((await ribbon()).buttons.length, 0, "removed button");
      t.assertEq((await check()).json.rules.length, 0, "removed rule");
    });
  },
};
