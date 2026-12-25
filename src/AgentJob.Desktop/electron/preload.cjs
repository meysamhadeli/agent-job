const { contextBridge } = require('electron');

const apiArgument = process.argv.find((value) => value.startsWith('--agentjob-api='));
const apiBaseUrl = apiArgument ? apiArgument.slice('--agentjob-api='.length) : 'http://localhost:5229';

contextBridge.exposeInMainWorld('agentJobDesktop', {
  apiBaseUrl,
  isDesktop: true,
  platform: process.platform,
});
