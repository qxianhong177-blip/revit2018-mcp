'use strict';

// revit2018-mcp is a configuration-only DeepSeek Harness bundle for Windows x64
// + Autodesk Revit 2018 + Python 3.8+. DSH applies cordis.patch.yml, which
// wires the Python stdio MCP server (52 tools) and the setup/safety guardrail
// skill into a profile without build scripts or runtime npm dependencies.
const path = require('node:path');

module.exports = {
  name: 'revit2018-mcp',
  version: '5.2.3',
  kind: 'configuration-only DSH bundle',
  patch: path.join(__dirname, 'cordis.patch.yml'),
  mcpScript: path.join(__dirname, 'src', 'revit2018_mcp.py'),
  skillDir: path.join(__dirname, 'skills'),
  installerScript: path.join(__dirname, 'install.ps1'),
};
