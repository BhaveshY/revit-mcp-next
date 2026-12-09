// S76 doc titles and user docs (P-DOCS, P-FAMILY): a family doc titled like a doc number ("03") must win over doc #3,
// so a write or a close never lands on the wrong doc:
//   - set_target / edit_family load_into into= with a bare number pick the doc with that exact title; #n stays the number;
//   - load_into accepts a family doc as target (reloads a nested family into its host);
//   - manage_document close save:false refuses a modified doc that was not opened through MCP (UNSUPPORTED_OP, reason
//     unsaved_user_doc), with no confirm to get past it. test.open_doc (raw pipe) opens the file outside any MCP
//     request, the way a user would.
import { existsSync } from "node:fs";
import { join } from "node:path";
import { rawAddin, requireTestOps, sleep } from "./R5-busy.mjs";

const bare = (title) => String(title ?? "").replace(/\.(rvt|rfa)$/i, "");

/** Waits for a running job (j#) through job_status; returns the final result. */
async function settle(t, r, label) {
  let current = r;
  for (let i = 0; i < 12 && current.status === "running"; i++) {
    const ref = current.json?.job ?? current.json?.ref;
    t.assert(ref, `${label}: running result names its job`);
    current = await t.call("job_status", { id: ref, wait: 30 }, { timeoutMs: 60_000 });
  }
  return current;
}

export default {
  id: "S76",
  title: "Doc titles like numbers win over #n; load_into a host family; close refuses unsaved docs MCP did not open",
  profiles: ["full"],
  years: "each",
  async run(t) {
    const addin = rawAddin(t);
    await requireTestOps(t, addin);

    const project = await t.step("disposable project; its doc number names the host family", async () => {
      const { r, path } = await t.newProject("S76A");
      t.assertEq(r.status, "ok", "new_project");
      t.setTargetPath(path);
      const n = /#(\d+)/.exec(r.notices.find((x) => x.startsWith("TARGET_NOW")) ?? "")?.[1];
      t.assert(n, `TARGET_NOW names the doc number: ${r.notices.join(" | ")}`);
      return { n, path, num: n.padStart(2, "0") };
    });
    const NUM = project.num; // e.g. "03" while the project is doc #3
    const hostPath = join(t.yearDir, `${NUM}.rfa`);
    const nestedPath = join(t.yearDir, "S76 Nested.rfa");

    const families = await t.step("two saved families: the host (closed again) and a nested one", async () => {
      for (const path of [hostPath, nestedPath]) {
        const r = await t.call("manage_document", { op: "new_family", template: "Metric Generic Model", path }, { timeoutMs: 120_000, allowError: true });
        if (r.status === "error" && r.code === "NOT_FOUND") {
          t.log(`no 'Metric Generic Model' template on this PC: ${r.summary}`);
          return false;
        }
        t.assertEq(r.status, "ok", `new_family ${path}`);
        t.assert(existsSync(path), `saved: ${path}`);
      }
      t.setTargetPath(nestedPath);
      const closed = await settle(t, await t.call("manage_document", { op: "close", doc: hostPath }), "close host");
      t.assertEq(closed.status, "ok", "host closed (unmodified, no confirm)");
      return true;
    });
    if (!families) return;

    await t.step("the host family opens outside MCP (test.open_doc), like a user opening it", async () => {
      const r = await addin.call("test.open_doc", { path: hostPath });
      t.assert(r.ok, `test.open_doc: ${JSON.stringify(r).slice(0, 300)}`);
      for (let i = 0; i < 30; i++) {
        const status = await t.call("status", { detail: "full" });
        if ((status.json?.docsFull ?? []).some((d) => d.path && d.path.toLowerCase() === hostPath.toLowerCase())) return;
        await sleep(1_000);
      }
      t.assert(false, `${hostPath} did not open within 30 s`);
    });

    try {
      await t.step(`doc "${NUM}" is the family titled ${NUM}, #${project.n} is still the project`, async () => {
        t.assertEq(bare((await t.call("set_target", { doc: NUM })).doc?.title), NUM, "a bare number matches the exact title first");
        t.assertEq(bare((await t.call("set_target", { doc: `#${project.n}` })).doc?.title), "S76A", "#n is always the doc number");
      });

      await t.step(`load_into into "${NUM}" reloads the nested family into the host family doc`, async () => {
        t.setTargetPath(nestedPath);
        const r = await t.call("edit_family", { op: "load_into", doc: "S76 Nested", into: [NUM] });
        t.assertEq(r.status, "ok", "load_into a family doc");
        t.assertEq(r.json?.loaded?.length, 1, "one target");
        t.assertEq(bare(r.json.loaded[0].doc), NUM, "loaded into the host family, not the project");
      });

      await t.step("close save:false refuses the modified doc MCP did not open; it stays open", async () => {
        const r = await t.expectError("manage_document", { op: "close", doc: NUM, save: false }, "UNSUPPORTED_OP");
        t.assertMatch(r.text, /unsaved_user_doc/, "reason unsaved_user_doc");
        t.assert(!r.json?.confirm, "no confirm token to get past it");
        const status = await t.call("status", { detail: "full" });
        t.assert((status.json?.docsFull ?? []).some((d) => d.path && d.path.toLowerCase() === hostPath.toLowerCase()), "the host is still open");
      });
    } finally {
      // The harness cleanup closes with save:false, which this doc refuses now: save and close it here.
      await t.call("manage_document", { op: "close", doc: hostPath, save: true }, { allowError: true, timeoutMs: 120_000 });
    }
  },
};
