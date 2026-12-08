# Error decision table

The full per-code rules for `revit` tool errors (the `revit` skill keeps only the rules that go beyond a result's `fix:` line). Every error ends with `fix:`, `ask the user:` or `retry in N s`; this table explains each code.

"Ask" means: stop, tell the user the fix text, and wait. "Once" means retry at most once. Codes marked * may have changed the model; all others guarantee that nothing changed.

**Revit and connection**

| Code | Do this |
|---|---|
| NO_REVIT_RUNNING | Ask: start Revit 2024 or 2027 with the revit-mcp-next add-in and open the model (or the named doc). Then `status {}`. |
| REVIT_STARTING | Wait 10 s, then `status {}` once. |
| REVIT_EXITED * | Ask the user to restart Revit and open the model. Then `status {"include":["writes"]}` to see whether your last write landed before repeating anything. |
| ADDIN_PIPE_MISSING, ADDIN_OUTDATED | Ask the user to restart Revit (the fix names the year and log). |
| ADDIN_NEWER_THAN_BROKER | Ask: re-run the revit-mcp-next installer, then start a new chat thread. |
| AUTH_MISMATCH, AUTH_NOT_CONFIGURED, BRIDGE_ACCESS_DENIED | Ask, quoting the fix (re-run the installer, restart Revit, same non-elevated Windows user). |
| BRIDGE_BUSY, REVIT_QUEUE_FULL | Wait 10 s, retry once. |
| REVIT_BUSY | If the fix is `job_status {"id":"j4"}` (your own work), call it. Otherwise wait 15 s and retry once; still busy: tell the user what Revit is doing. |
| REVIT_DIALOG_OPEN | `ui {"op":"dialogs"}`, then `ui {"op":"press","button":"Cancel"}` (or Close) only. Any other button: show the user the dialog and ask. Then retry the original call. |
| REVIT_NOT_RESPONDING | Ask: check Revit (it may be busy in a native operation). Retry once after the user answers. |
| REVIT_EDIT_MODE_OR_COMMAND | Ask: press Esc twice or click Finish in Revit. Retry once after the user answers. |
| REVIT_SHUTTING_DOWN | Ask: wait until Revit has closed or restart it. |
| REQUEST_CANCELLED | Nothing ran. Repeat only if the user still wants it. |
| REQUEST_ID_CONFLICT | Retry once after 1 s. |
| RESPONSE_TOO_LARGE, RESPONSE_SERIALIZATION_FAILED | Use the fix: the same call with a smaller `limit` (or fewer fields). |
| CATALOG_MISSING | Ask: the add-in must be rebuilt or reinstalled, then restart Revit. |
| INTERNAL_ERROR * | Retry once. If it fails again, ask the user to report the requestId in the fix. |

**Target document**

| Code | Do this |
|---|---|
| NO_OPEN_DOCUMENT | Ask the user to open a model, or with a path the user gave you: `manage_document {"op":"open","path":"C:\\Projects\\Site.rvt"}`. |
| TARGET_AMBIGUOUS | Several docs match. Pick the option the user meant: `set_target {"doc":"#2"}`. Unclear: show the options and ask. |
| TARGET_CHANGED | Nothing was written. The fix offers the same call (writes into the new doc), or `set_target` back. If the user wants the new doc, repeat the identical call; otherwise call the `set_target` alternative. Unsure: ask. |
| TARGET_CLOSED, DOC_NOT_OPEN | Follow the fix: `manage_document open` with the path (only if the user wants it reopened), `set_target` to another doc, or `status {}`. |
| TARGET_STALE | `status {}`, then repeat. |
| FAMILY_DOC_REQUIRED | Follow the fix: `edit_family {"op":"open","family":"<name>"}` or `set_target` to the family doc. |
| PROJECT_DOC_REQUIRED | `set_target` to a project (fix lists options), then repeat. |
| DOC_READ_ONLY | `set_target` to the editable copy if the fix names one; else ask. |
| LINK_READ_ONLY | Linked elements cannot be edited. Ask the user whether to open the linked model itself. |
| NEEDS_ACTIVE_DOC | Call the fix `ui {"op":"activate_doc","doc":"#2"}`, then repeat. (Only `ui` select/zoom/views and `undo` need this.) |

**Outcome of a call**

| Code | Do this |
|---|---|
| WRITE_STILL_RUNNING * | `job_status {"id":"w17"}` (the w# from the fix). Never repeat the write. |
| READ_STILL_RUNNING | `job_status {"id":"j3"}`, or repeat the identical call (it returns the cached result). |
| WRITE_OUTCOME_UNKNOWN * | Ask: reopen the model and check whether the change is there. Never repeat the write blindly. |
| REVIT_TRANSACTION_ROLLED_BACK | Nothing kept. Read the listed failures, call the `help` in the fix, fix the named element or value, repeat. |
| REVIT_REFUSED | The Revit API said no (message quoted). Call the `help` in the fix, change the input, or ask the user. |
| UNSUPPORTED_OP | Use the alternative in the fix if given; otherwise ask the user to do that step by hand. |
| UNSUPPORTED_VERSION | Use the alternative in the fix, or tell the user it needs a newer Revit. |

**Arguments and names**

| Code | Do this |
|---|---|
| INVALID_ARGS | The fix is a corrected call built from your values. Check the values still mean what the user asked, then send it. Without one, call `help {"tool":"<tool>","op":"<op>"}`. |
| UNKNOWN_OP | The fix repeats the call with the closest op. Check it is the op you meant; else `help {"tool":"<tool>"}`. |
| NOT_FOUND | The fix repeats the call with the nearest candidate. Use it only if it clearly is the same thing (spelling, case, family prefix). Otherwise `list` the kind and ask the user. |
| AMBIGUOUS_NAME | Pick the candidate the user meant (exact name or id); unsure: show the options and ask. |
| NAME_TAKEN | The fix uses the next free name or number. Fine for new sheets, levels, rooms; ask if the user gave that exact name. |
| NOT_EDITABLE | Owned by another user, or changed in central: follow the fix (`worksharing {"op":"reload_latest"}` then retry), or ask. |
| TEMPLATE_CONTROLLED | The view template controls it. The fix edits the template, which changes every view using it: ask the user first. Or remove the template only if the user agrees: `edit_views {"op":"set","view":"Level 1","template":"none"}`. |
| NO_TAG_FAMILY | Ask the user for a tag family .rfa path, then `place_family {"op":"load","path":"<path>"}`, then repeat. |
| LEGEND_NEEDS_SEED | Ask: create one empty legend view in Revit once. |
| CANNOT_CLOSE_ACTIVE, LAST_VIEW | Ask the user to close it in Revit (or follow the fix). |
| SAVE_AS_REQUIRED | Ask where to save, then `manage_document {"op":"save_as","path":"<path the user gave>"}` (for a family doc: `edit_family {"op":"save_as","doc":"#3","path":"<path>"}`). |
| EXPORTER_MISSING | Ask: install the exporter, or choose another format. |
| CAPTURE_GPU_UNAVAILABLE | Repeat with `"style":"hidden"` (the fix does that). |
| CAPTURE_NOT_EXPORTABLE | Schedules: `read_schedule`; otherwise pick a graphical view with `list {"kind":"views","graphical":true}`. |
| ELEMENTS_PINNED | Ask; only if the user agrees, repeat with `"allow_pinned":true`. |
| EXPECT_MISMATCH | Nothing deleted. Repeat with `"preview":true` to see the real delete set, then ask. |
| NEEDS_TYPES | Say which family types: `"types":["*"]` changes every type; or list the types. |
| NOT_EDITABLE_FAMILY | System, in-place or protected family: pick a loadable family (`list {"kind":"families"}`). |
| FORMULA_INVALID | Correct the formula (names are case-sensitive, lengths carry units: `'900 mm'`) and repeat. |
| PARAM_HAS_FORMULA | Value comes from a formula: the fix clears it first with `edit_family set_formula` `""`. Ask if the formula matters. |
| PARAM_IN_USE | Ask: remove its uses first, or keep the parameter. |
| SHARED_PARAM_FILE_MISSING, SHARED_PARAM_RENAME | Ask, quoting the fix. |

**Confirm tokens, pages, handles, jobs**

| Code | Do this |
|---|---|
| CONFIRM_STALE | Affected elements changed. Repeat the original call without `confirm` for a new plan and ask the user again. |
| CONFIRM_EXPIRED | Tokens live 10 min, single use. Repeat the original call without `confirm`; ask again. |
| CONFIRM_MISMATCH | Send only op and confirm: use the fix call. |
| PAGE_EXPIRED, HANDLE_EXPIRED, CAPTURE_GONE | Repeat the call that produced it (the fix gives it), then continue. |
| JOB_UNKNOWN, OUTCOME_EXPIRED | Ids do not survive a server restart: `status {"include":["writes"]}` shows recent writes. |

**Undo, dialogs, C#**

| Code | Do this |
|---|---|
| UNDO_BLOCKED | A newer change is not yours. If the fix is `undo {"mode":"compensate"}`, use it; else ask the user to press Ctrl+Z in Revit. |
| UNDO_UNCONFIRMED * | `get_changes {"since":"last"}` to see what happened. |
| IRREVERSIBLE | Ask: press Ctrl+Z in Revit to undo it. |
| DIALOG_NOT_FOUND, BUTTON_NOT_FOUND | `ui {"op":"dialogs"}` and use a listed button. |
| DIALOG_PROTECTED | Ask: the user presses that button in Revit if they want it. |
| CODE_EXECUTION_DISABLED, CODE_EXECUTION_DECLINED | Use a tool instead. Only the user may enable or allow C#; never edit settings.json. |
| CODE_EXECUTION_UNAVAILABLE | `status {"detail":"full"}` shows why; use a tool. |
| CODE_COMPILE_ERROR, CODE_DENIED_API, CODE_TIMEOUT, CODE_RUNTIME_ERROR | Fix the code at the reported line and run again in `dry_run`. |

Any other code: `help {"topic":"<CODE>"}`.

Warnings never fail a call: REVIT_WARNING, REVIT_DIALOG_ANSWERED, VALUE_CLAMPED, PARAM_IGNORED (a param was not used: check your spelling), PARAM_RENAMED, PARTIAL_RESULT, FITTING_FAILED, IDS_GONE, LATE_RESULT, SETTINGS_INVALID. Mention relevant ones to the user.

