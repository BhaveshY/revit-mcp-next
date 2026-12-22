import type { ToolContextImpl } from "./framework/context.js";
import type { ToolOutcome } from "./framework/types.js";

export const RESULT_MIME = "text/html;profile=mcp-app";

type Row = { id: string; label: string; detail: string; param?: string };
type Table = { cols?: string[]; rows?: unknown[][] };
type RuleResult = Table & { name: string; rule: {param: string; test: string; value?: string} };
type Results = Table & {
  link?: unknown;
  checks?: { rooms: Table; duplicates: Table; sheet_overflow: Table; untagged: { categories?: Record<string, { ids: number[] }> } };
  rules?: RuleResult[];
};

// Only identities from the returned page or QA sample can be used by the app. Never
// interpret arbitrary nested ids (e.g. linked models or type ids) as editable elements.
export function resultCard(ctx: ToolContextImpl, outcome: ToolOutcome) {
  if (outcome.status !== "ok") return;
  const data = outcome.data as Results | undefined;
  if (ctx.args.card && ctx.key === "set_parameters" && ctx.args.preview === true)
    return { plan: (outcome.data as { confirm?: string })?.confirm, summary: outcome.summary };
  if (!data || !["find_elements", "check_model.design_qa", "check_model.standards"].includes(ctx.key)) return;
  const doc = ctx.resultDoc;
  if (!doc?.key || !doc.rid || !ctx.lastInstanceId || !outcome.doc?.n || ctx.args.link || data.link) return;
  const rows: Row[] = [];
  function add(value: unknown, label: string, detail: string, param?: string) {
    const id = String(value);
    if (rows.length < 50 && /^[1-9]\d*$/.test(id) && Number.isSafeInteger(Number(id)))
      rows.push({ id, label: label.slice(0, 100), detail: detail.slice(0, 150), param });
  }
  function table(t: Table, key: string, title?: string, rule?: RuleResult["rule"]) {
    const cols = t.cols ?? [];
    const index = cols.indexOf(key);
    if (index < 0) return;
    for (const row of t.rows ?? []) {
      const fields = cols.flatMap((c, i) => i !== index && row[i] != null && typeof row[i] !== "object" ? [String(row[i])] : []);
      add(row[index], title ?? (fields.shift() || "Element"), rule
        ? rule.param + " " + rule.test + " " + (rule.value ?? "") + " · current " + (fields[0] || "empty")
        : fields.slice(0, 4).join(" · "), rule?.param);
    }
  }
  if (ctx.key === "find_elements") table(data, "id");
  if (data.checks) {
    const qa = data.checks;
    table(qa.rooms, "id", "Room");
    table(qa.duplicates, "duplicate", "Duplicate");
    table(qa.sheet_overflow, "viewport", "Outside sheet");
    for (const [category, group] of Object.entries(qa.untagged.categories ?? {}))
      for (const id of group.ids) add(id, "Untagged", category);
  }
  for (const rule of data.rules ?? []) table(rule, "id", rule.name, rule.rule);
  if (!rows.length) return;
  const card = ctx.session.cards.add({ instanceId: ctx.lastInstanceId, key: doc.key, rid: doc.rid, generation: doc.generation, ids: rows.map(r => r.id) });
  return { revit: { card, doc: "#" + outcome.doc.n, title: doc.title, rows } };
}

// Static, sandboxed MCP App. Model content is assigned via textContent or input.value only.
export const RESULT_HTML = String.raw`<!doctype html>
<html lang="en"><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
<style>
*{box-sizing:border-box}body{margin:0;color:var(--color-text-primary,CanvasText);background:transparent;font:14px/1.45 var(--font-sans,system-ui);color-scheme:light dark}
[hidden]{display:none!important}header,section,.line,form{display:flex;align-items:center;gap:8px;flex-wrap:wrap}
header{justify-content:space-between;margin:6px 0 10px}strong{overflow-wrap:anywhere}small{opacity:.75}
button,input{color:inherit;font:inherit;border:1px solid color-mix(in srgb,currentColor 24%,transparent);border-radius:8px;background:transparent;padding:7px 10px}
button{cursor:pointer}button:disabled{opacity:.5;cursor:default}button:hover:not(:disabled),button[aria-pressed=true]{background:color-mix(in srgb,#3985ce 15%,transparent)}
#list{max-height:228px;overflow:auto;display:grid;gap:4px}#list button{display:flex;align-items:center;text-align:left;gap:12px;width:100%;overflow-wrap:anywhere}
#list span{flex:1}#list small{display:block}code{font:12px var(--font-mono,monospace);opacity:.75}
section,form{margin-top:10px}input{flex:1;min-width:110px;width:120px}.primary{background:#176244;color:white;border-color:#176244}
.primary:hover:not(:disabled){background:#124e36}p{margin:8px 0;white-space:pre-wrap;overflow-wrap:anywhere;font-size:13px}
</style>
<pre hidden style="white-space:pre-wrap;overflow-wrap:anywhere;max-height:300px;overflow:auto"></pre>
<main hidden><header><strong></strong><small id="count"></small></header>
<div id="list" aria-label="Results"></div>
<section><button id="select">Select</button><button id="zoom">Select and zoom</button><button id="edit">Edit parameter</button></section>
<form hidden><input aria-label="Parameter name" placeholder="Parameter" required><input aria-label="New value" placeholder="New value" required><button id="preview" type="button">Preview</button></form>
<p role="status" aria-live="polite"></p>
<div class="line" hidden><button class="primary" id="apply">Apply edit</button><button id="cancel">Cancel</button></div>
</main>
<script>
const $=s=>document.querySelector(s), pending=new Map(), form=$("form"), plan=$(".line"), statusLine=$("p");
const [parameter,value]=form.querySelectorAll("input");
let seq=0,model,row,token,busy=false;
const send=msg=>parent.postMessage({jsonrpc:"2.0",...msg},"*");
function request(method,params){
 return new Promise((resolve,reject)=>{
  const id=++seq;
  const timer=setTimeout(()=>{pending.delete(id);reject(Error("No response. Check Revit and job_status before retrying."))},90000);
  pending.set(id,msg=>{clearTimeout(timer);msg.error?reject(Error(msg.error.message)):resolve(msg.result)});
  send({id,method,params});
 });
}
function clearPlan(){token=null;plan.hidden=true;statusLine.textContent=""}
function choose(index){
 if(busy)return;
 row=model.rows[index];clearPlan();form.hidden=true;parameter.value=row.param||"Comments";value.value="";
 Array.from($("#list").children).forEach((b,i)=>b.setAttribute("aria-pressed",String(index===i)));
}
function render(result){
 const data=result?._meta?.revit;
 if(busy)return;
 $("pre").hidden=!!data;
 $("main").hidden=!data;
 if(!data){
  $("pre").textContent=result?.content?.filter(x=>x.type==="text").map(x=>x.text).join("\n")||"No results";
  return;
 }
 model=data;$("strong").textContent=model.title;$("#count").textContent=model.rows.length+" shown";
 $("#list").replaceChildren(...model.rows.map((r,i)=>{
  const b=document.createElement("button"),label=document.createElement("span"),sub=document.createElement("small"),id=document.createElement("code");
  label.textContent=r.label;sub.textContent=r.detail;label.append(sub);id.textContent="#"+r.id;
  b.append(label,id);b.onclick=()=>choose(i);return b;
 }));choose(0);
}
async function act(action){
 if(busy||!row)return;
 const applying=action==="apply",preview=action==="preview";
 if(applying&&!token)return;
 const target={doc:model.doc,card:model.card,ids:[row.id]};
 const args=applying?{confirm:token}:preview?{...target,preview:true,values:{[parameter.value.trim()]:value.value}}:{...target,op:"select",zoom:action==="zoom"};
 busy=true;clearPlan();statusLine.textContent="Waiting for Revit…";
 const controls=[...document.querySelectorAll("button,input")];controls.forEach(b=>b.disabled=true);
 try{
  const result=await request("tools/call",{name:preview||applying?"set_parameters":"ui",arguments:args});
  const text=result.content?.[0]?.text||"No response";
  const summary=result.isError?text:text.split("\n")[0];
  statusLine.textContent=summary;
  if(preview&&!result.isError&&result._meta?.plan){
   token=result._meta.plan;plan.hidden=false;
   statusLine.textContent=model.title+" · #"+row.id+" · "+parameter.value+" → "+value.value+"\n"+summary;
  }
  if(applying&&!result.isError){form.hidden=true;statusLine.textContent+="\nRefresh results before another edit."}
 }catch(e){statusLine.textContent=e.message}
 finally{busy=false;controls.forEach(b=>b.disabled=false)}
}
$("#select").onclick=()=>act("select");$("#zoom").onclick=()=>act("zoom");
$("#edit").onclick=()=>{clearPlan();form.hidden=!form.hidden;if(!form.hidden)parameter.focus()};
// Sandboxed hosts commonly disable native form submissions.
form.oninput=clearPlan;
$("#preview").onclick=()=>{if(form.reportValidity()&&parameter.value.trim())act("preview")};
form.onkeydown=e=>{if(e.key==="Enter"){e.preventDefault();$("#preview").click()}};
$("#apply").onclick=()=>act("apply");$("#cancel").onclick=clearPlan;
window.addEventListener("message",e=>{
 const m=e.data;if(e.source!==parent||m?.jsonrpc!=="2.0")return;
 if(m.method==="ui/notifications/tool-result")render(m.params);
 else if(m.method==="ui/resource-teardown")send({id:m.id,result:{}});
 else if(!m.method&&pending.has(m.id)){const finish=pending.get(m.id);pending.delete(m.id);finish(m)}
});
request("ui/initialize",{appInfo:{name:"Revit results",version:"1.0.0"},appCapabilities:{},protocolVersion:"2026-01-26"}).then(()=>{
 send({method:"ui/notifications/initialized"});
 new ResizeObserver(()=>send({method:"ui/notifications/size-changed",params:{height:document.body.scrollHeight}})).observe(document.body);
}).catch(()=>{});
</script></html>`;
