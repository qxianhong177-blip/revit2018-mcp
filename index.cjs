'use strict';

// revit2018-mcp is a configuration-only DeepSeek Harness bundle. DSH applies
// cordis.patch.yml, which wires the zero-dependency Python stdio MCP server
// (52 native Autodesk Revit 2018 tools) and the bundled workflow skill into a
// profile without build scripts or runtime npm dependencies.
const path = require('node:path');

module.exports = {
  name: 'revit2018-mcp',
  version: '5.2.2',
  kind: 'configuration-only DSH bundle',
  patch: path.join(__dirname, 'cordis.patch.yml'),
  mcpScript: path.join(__dirname, 'src', 'revit2018_mcp.py'),
  skillDir: path.join(__dirname, 'skills'),
  installerScript: path.join(__dirname, 'install.ps1'),
};
