const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');
const path = require('node:path');
const html = fs.readFileSync(path.join(__dirname, '../../Tools/Host/wwwroot/index.html'), 'utf8');
const ids = [...html.matchAll(/\bid="([^"]+)"/g)].map(x=>x[1]);
assert.equal(ids.length,new Set(ids).size,'控件ID不能因搬移而重复');
const section = name => html.slice(html.indexOf('<section id="sec-'+name+'"'),html.indexOf('</section>',html.indexOf('<section id="sec-'+name+'"')));
for (const id of ['wxxzSampleRecord1','wxxzVoiceCheck','wxxzSpeechEngine','wxxzConnect']) {
  assert.ok(section('platform').includes('id="'+id+'"'),'设备设置归入身体与感官');
  assert.ok(!section('chat').includes('id="'+id+'"'),'对话页不再堆放设备设置');
}
for (const id of ['wxxzCallStart','wxxzCallStop','content','transcript','momentTypeFilter','momentPlatformFilter'])
  assert.ok(section('chat').includes('id="'+id+'"'),'保留对话和经历操作');
assert.ok(html.indexOf('<h2>上下文与运行节奏</h2>')>html.indexOf('id="modelBox"'),'运行设置独立于供应商编辑区');
const nodes = new Map();
class Element {
  constructor() { this.value = ''; this.children = []; this.dataset = {}; this.scrollHeight = 100; this.clientHeight = 40; this.scrollTop = 60; this.listeners = {}; }
  set innerHTML(value) { this.html = value; this.children = []; }
  get innerHTML() { return this.html; }
  append(...children) { this.children.push(...children); }
  insertBefore(child) { this.children.unshift(child); }
  addEventListener(type, listener) { this.listeners[type] = listener; }
  querySelectorAll(selector) { return this.children.flatMap(child =>
    '.' + child.className === selector ? [child] : child.querySelectorAll(selector)); }
}
const node=id=>{
  if(!nodes.has(id))nodes.set(id,new Element());
  return nodes.get(id);
};
const reads=[];
const timers=[];
let recallRows=[];
node('sec-chat').classList = {contains: name => name === 'active'};
const sandbox={ $:node, currentUsername:'本人',esc:x=>String(x).replaceAll('<','&lt;').replaceAll('>','&gt;'),
  document:{createElement:()=>new Element(),addEventListener(){}},renderTurn(){},ensureWxxzMonitorPolling(){},pollWxxzMonitor:async()=>{},
  setTimeout: callback => timers.push(callback), logLine: message => assert.fail(message),
  api:async url=>{
    reads.push(url);
    if(url==='/moments/catalog')return {types:[{id:'hearing',label:'我听见'}],platforms:[{id:'wxxz',label:'小智开发板'}]};
    if(url==='/turns/last')return {};
    if(url==='/moments/incoming/recollections')return ['【我想起】\n<完整召回>'];
    return [{role:'本人',type:'hearing',typeLabel:'我听见',sourcePlatform:'wxxz',platformLabel:'小智开发板',content:'<原始语音>',createdUnixMs:1}, ...recallRows];
  }
};
vm.createContext(sandbox);
vm.runInContext(html.slice(html.indexOf('  async function loadChat()'),html.indexOf('  let wxxzSession =')),sandbox);
(async()=>{
  await sandbox.loadChat();
  assert.match(node('momentTypeFilter').innerHTML,/我听见/);
  assert.match(node('momentPlatformFilter').innerHTML,/小智开发板/);
  node('momentTypeFilter').value='hearing'; node('momentPlatformFilter').value='wxxz';
  await sandbox.refreshTranscript();
  const { pathname, searchParams } = new URL(reads.at(-1), 'http://localhost');
  assert.equal(pathname, '/moments');
  assert.equal(searchParams.get('source'), 'all');
  assert.equal(searchParams.get('type'), 'hearing');
  assert.equal(searchParams.get('platform'), 'wxxz');
  assert.equal(searchParams.get('includeRecollections'), 'true');
  const row=node('transcript').children.at(-1).innerHTML;
  assert.match(row,/我听见/);assert.match(row,/小智开发板/);assert.match(row,/&lt;原始语音&gt;/);
  assert.doesNotMatch(row,/<原始语音>/,'原文不能作为HTML执行');
  recallRows = [{id:'reply', type:'expression', recollectionMomentId:'incoming', recollectionPreview:'【我想起】\n<召回预览>'}];
  sandbox.queueChatRefresh(); sandbox.queueChatRefresh();
  assert.equal(timers.length, 1, '同一批实时信号合并刷新');
  await timers.shift()();
  const detail = node('transcript').children.at(-1).children[0];
  assert.equal(detail.children[0].textContent, '【我想起】');
  assert.equal(detail.children[0].children[0].textContent, '<召回预览>', '合上时可看到文字预览');
  detail.open = true;
  await detail.listeners.toggle();
  assert.equal(reads.at(-1), '/moments/incoming/recollections', '只看回复时沿原消息读取完整材料');
  assert.equal(detail.children[1].children[0].textContent, '<完整召回>');
  sandbox.queueChatRefresh();
  await timers.shift()();
  assert.equal(node('transcript').children.at(-1).children[0], detail, '自动刷新保留已展开内容');
  console.log('Moment layout UI checks passed: controls relocated, IDs unique, independent filters and escaped timeline.');
})().catch(e=>{console.error(e);process.exitCode=1;});
