# Copilot MCP bridge for Navisworks Manage 2025

This local MCP server connects VS Code Copilot to the currently running Navisworks Manage 2025 instance.

## What it can do

- Read document context, selection, model-item properties, saved viewpoints, selection sets and clash results.
- Search item names and property values and summarize numeric properties.
- Change the current selection or item visibility.
- Create, activate and rename viewpoints; create, apply and delete saved selection sets.
- Create and edit clash tests, run a test, and update clash-result status, description or assignee.

It does not edit source-model geometry or overwrite model files. Visibility, viewpoints, selection sets and clash data are document changes; save the Navisworks document to retain them. Quantity values are reported in Navisworks API units and are not converted to project display units.

## Local architecture

The Navisworks add-in hosts a small HTTP bridge bound only to `127.0.0.1` and dispatches Navisworks API work onto the UI thread. It generates a local bearer token in `%APPDATA%\NavisworksMcp\bridge.json`. The Node MCP process reads that file and exposes tools over stdio. The token is not stored in VS Code's MCP configuration.

The add-in is packaged as an Autodesk `.bundle` for Navisworks Manage 2025 and installed per Windows user under `%APPDATA%\Autodesk\ApplicationPlugins`. The MCP server is registered in the VS Code user-level `mcp.json`, so it is available across workspaces.

In Navisworks, open the **Tool add-ins 1** ribbon tab and select **Copilot Navisworks MCP** to confirm the bridge is running and see how to access the MCP tools from VS Code Copilot Chat.

## Install

From this directory, run:

```powershell
npm install
npm run install-bridge
```

The install command builds `CopilotNavisworksMcp.bundle`, installs it under Autodesk's per-user `ApplicationPlugins` directory, and registers the MCP server. Restart Navisworks Manage 2025 and reload the VS Code window. Open a model in Navisworks before using model-specific tools. The MCP server can start before Navisworks; it reports a clear connection error until the add-in is running.

## Verify

With Navisworks Manage 2025 running, open a model, then run:

```powershell
npm test
```

The test checks the MCP handshake, advertised tools and live Navisworks context.

## Uninstall

From this directory, run:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\install.ps1 -Uninstall
```

This removes the installed Navisworks `.bundle` (and any legacy bridge plugin folder) and the `navisworks` entry from the VS Code user-level MCP configuration; other MCP server entries are preserved.
