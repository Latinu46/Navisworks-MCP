import assert from "node:assert/strict";
import { resolve } from "node:path";
import { Client } from "@modelcontextprotocol/sdk/client/index.js";
import { StdioClientTransport } from "@modelcontextprotocol/sdk/client/stdio.js";

const serverPath = resolve(import.meta.dirname, "..", "src", "server.mjs");
const client = new Client({ name: "navisworks-mcp-smoke-test", version: "0.1.0" });
const transport = new StdioClientTransport({
  command: process.execPath,
  args: [serverPath],
  env: process.env,
});

try {
  await client.connect(transport);
  const { tools } = await client.listTools();
  const names = new Set(tools.map((tool) => tool.name));
  assert(names.has("navisworks_get_context"), "context tool is registered");
  assert(names.has("navisworks_create_clash_test"), "clash test tool is registered");
  assert(names.has("navisworks_set_visibility"), "visibility tool is registered");

  const response = await client.callTool({
    name: "navisworks_get_context",
    arguments: {},
  });
  assert.notEqual(response.isError, true, "bridge responds to a context request");
  const context = response.structuredContent;
  assert.equal(context.connected, true);
  console.log(
    `MCP tools registered: ${tools.length}; bridge connected; ` +
      `document loaded: ${context.documentLoaded}; model items: ${context.itemCount ?? 0}.`,
  );
} finally {
  await client.close();
}
