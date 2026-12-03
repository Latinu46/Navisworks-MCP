import { readFile } from "node:fs/promises";
import { join } from "node:path";
import { McpServer } from "@modelcontextprotocol/sdk/server/mcp.js";
import { StdioServerTransport } from "@modelcontextprotocol/sdk/server/stdio.js";
import { z } from "zod";

const stateFile = join(
  process.env.APPDATA ?? join(process.env.USERPROFILE ?? "", "AppData", "Roaming"),
  "NavisworksMcp",
  "bridge.json",
);

async function callBridge(command, input = {}) {
  let state;
  try {
    state = JSON.parse(await readFile(stateFile, "utf8"));
  } catch (error) {
    if (error.code === "ENOENT") {
      throw new Error(
        "Navisworks 2025 bridge is not running. Start Navisworks Manage 2025 and try again.",
      );
    }
    throw new Error(`Could not read the Navisworks bridge state: ${error.message}`);
  }

  const controller = new AbortController();
  const timeout = setTimeout(() => controller.abort(), 120_000);
  try {
    const response = await fetch(`http://127.0.0.1:${state.port}/api`, {
      method: "POST",
      headers: {
        authorization: `Bearer ${state.token}`,
        "content-type": "application/json",
        connection: "close",
      },
      body: JSON.stringify({ command, input }),
      signal: controller.signal,
    });

    let payload;
    try {
      payload = await response.json();
    } catch (error) {
      throw new Error(`Navisworks bridge returned invalid JSON: ${error.message}`);
    }
    if (!response.ok || payload.ok !== true) {
      throw new Error(payload.error ?? `Navisworks bridge returned HTTP ${response.status}`);
    }
    return payload.data;
  } catch (error) {
    if (error.name === "AbortError") {
      throw new Error("Navisworks did not respond within 120 seconds.");
    }
    if (error.cause?.code === "ECONNREFUSED" || error.code === "ECONNREFUSED") {
      throw new Error("Navisworks bridge is not responding. Restart Navisworks Manage 2025.");
    }
    throw error;
  } finally {
    clearTimeout(timeout);
  }
}

const server = new McpServer({
  name: "copilot-navisworks",
  version: "0.1.0",
});

function registerTool(name, title, description, inputSchema, command, makeInput) {
  server.registerTool(
    name,
    { title, description, inputSchema },
    async (args) => {
      const result = await callBridge(command, makeInput ? makeInput(args) : args);
      return {
        content: [{ type: "text", text: JSON.stringify(result) }],
        structuredContent: result,
      };
    },
  );
}

registerTool(
  "navisworks_get_context",
  "Get Navisworks context",
  "Read the active Navisworks Manage 2025 document, selection, viewpoints, selection sets, and clash-test counts.",
  {},
  "context",
  () => ({}),
);

registerTool(
  "navisworks_search_items",
  "Search model items",
  "Search item names and property values in the active Navisworks document. Optionally restrict matches to a property name.",
  {
    query: z.string().min(1).max(200),
    propertyName: z.string().max(120).optional(),
    limit: z.number().int().min(1).max(200).default(50),
  },
  "search_items",
);

registerTool(
  "navisworks_get_item_properties",
  "Get item properties",
  "Read property categories and values for up to 50 model items identified by their GUIDs.",
  { itemGuids: z.array(z.string().uuid()).min(1).max(50) },
  "item_properties",
);

registerTool(
  "navisworks_summarize_quantities",
  "Summarize numeric properties",
  "Sum a named numeric property across selected items (default) or the entire model. Values stay in Navisworks API units; mixed value types are rejected.",
  {
    propertyName: z.string().min(1).max(120),
    categoryName: z.string().max(120).optional(),
    selectedOnly: z.boolean().default(true),
  },
  "quantities",
);

registerTool(
  "navisworks_get_selection",
  "Get current selection",
  "Read the current Navisworks selection and return item GUIDs, names, and hierarchy paths.",
  {},
  "get_selection",
  () => ({}),
);

registerTool(
  "navisworks_set_selection",
  "Set current selection",
  "Replace the current Navisworks selection with the given item GUIDs. This changes only the current UI selection.",
  { itemGuids: z.array(z.string().uuid()).min(1).max(500) },
  "set_selection",
);

registerTool(
  "navisworks_set_visibility",
  "Change item visibility",
  "Hide or show the specified items in the active Navisworks document. Save the document to persist visibility changes.",
  {
    itemGuids: z.array(z.string().uuid()).min(1).max(500),
    hidden: z.boolean().default(true),
  },
  "set_visibility",
);

registerTool(
  "navisworks_unhide_all",
  "Unhide all items",
  "Reset hidden items to visible in the active document. This changes document state; save to persist it.",
  {},
  "unhide_all",
  () => ({}),
);

registerTool(
  "navisworks_list_viewpoints",
  "List saved viewpoints",
  "List saved viewpoints with their GUIDs and read-only state.",
  {},
  "list_viewpoints",
  () => ({}),
);

registerTool(
  "navisworks_create_viewpoint",
  "Create saved viewpoint",
  "Save the current Navisworks camera and runtime overrides as a named viewpoint in the active document.",
  { name: z.string().min(1).max(120) },
  "create_viewpoint",
);

registerTool(
  "navisworks_activate_viewpoint",
  "Activate saved viewpoint",
  "Switch the active Navisworks view to the saved viewpoint with the given GUID.",
  { viewpointGuid: z.string().uuid() },
  "activate_viewpoint",
);

registerTool(
  "navisworks_rename_viewpoint",
  "Rename saved viewpoint",
  "Rename a saved viewpoint in the active document.",
  { viewpointGuid: z.string().uuid(), name: z.string().min(1).max(120) },
  "rename_viewpoint",
);

registerTool(
  "navisworks_list_selection_sets",
  "List saved selection sets",
  "List saved selection and search sets in the active document.",
  {},
  "list_selection_sets",
  () => ({}),
);

registerTool(
  "navisworks_create_selection_set",
  "Create selection set",
  "Save the current non-empty selection as a named selection set in the active document.",
  { name: z.string().min(1).max(120) },
  "create_selection_set",
);

registerTool(
  "navisworks_apply_selection_set",
  "Apply selection set",
  "Replace the current selection with the contents of the saved selection set identified by GUID.",
  { selectionSetGuid: z.string().uuid() },
  "apply_selection_set",
);

registerTool(
  "navisworks_delete_selection_set",
  "Delete selection set",
  "Delete the saved selection set identified by GUID from the active document. This change is persistent when the document is saved.",
  { selectionSetGuid: z.string().uuid() },
  "delete_selection_set",
);

registerTool(
  "navisworks_list_clash_tests",
  "List clash tests",
  "Read clash-test names, types, statuses, tolerances, last-run times, and result counts.",
  {},
  "list_clash_tests",
  () => ({}),
);

registerTool(
  "navisworks_get_clash_results",
  "Read clash results",
  "Read results for a clash test by GUID, including status, description, distance, assignee, and paired items.",
  { testGuid: z.string().uuid(), limit: z.number().int().min(1).max(500).default(100) },
  "get_clash_results",
);

registerTool(
  "navisworks_create_clash_test",
  "Create clash test",
  "Create a clash test from two non-empty explicit selection sets. This adds persistent clash-test data to the active document.",
  {
    name: z.string().min(1).max(120),
    selectionSetA: z.string().min(1).max(120),
    selectionSetB: z.string().min(1).max(120),
    testType: z.enum(["Hard", "HardConservative", "Clearance", "Duplicate"]).default("Hard"),
    tolerance: z.number().nonnegative().default(0),
  },
  "create_clash_test",
);

registerTool(
  "navisworks_update_clash_test",
  "Update clash test",
  "Change a clash test name, type, or tolerance by GUID. This updates persistent clash-test data.",
  {
    testGuid: z.string().uuid(),
    name: z.string().min(1).max(120).optional(),
    testType: z.enum(["Hard", "HardConservative", "Clearance", "Duplicate"]).optional(),
    tolerance: z.number().nonnegative().optional(),
  },
  "update_clash_test",
);

registerTool(
  "navisworks_run_clash_test",
  "Run clash test",
  "Run the specified clash test in Navisworks Manage. This may take time and updates the test results stored in the active document.",
  { testGuid: z.string().uuid() },
  "run_clash_test",
);

registerTool(
  "navisworks_update_clash_result",
  "Update clash result",
  "Change a clash result status, description, or assignee by GUID. This edits persistent clash-result data.",
  {
    resultGuid: z.string().uuid(),
    status: z.enum(["New", "Active", "Reviewed", "Approved", "Resolved"]).optional(),
    description: z.string().max(2000).optional(),
    assignedTo: z.string().max(200).optional(),
  },
  "update_clash_result",
);

const transport = new StdioServerTransport();
await server.connect(transport);
