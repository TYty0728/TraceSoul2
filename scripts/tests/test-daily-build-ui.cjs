const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');
const path = require('node:path');
const html = fs.readFileSync(path.join(__dirname, '../../Tools/Host/wwwroot/index.html'), 'utf8');
const start = html.indexOf('  let dailyPlan = null;');
const end = html.indexOf('  async function loadLadder()', start);
assert.ok(start >= 0 && end > start);
class Element {
  constructor() { this.value = ''; this.children = []; this.disabled = false; this.textContent = ''; }
  replaceChildren() { this.children = []; this.textContent = ''; }
  appendChild(child) { this.children.push(child); }
}
const nodes = Object.fromEntries(['dailyDay', 'dailyStart', 'dailyPreflight', 'reviewTemperature', 'reviewSettingsStatus'].map(id => [id, new Element()]));
let posts = 0;
let settingsWrites = 0;
let lastAlert = '';
let status = { day: '2026-09-20', days: ['2026-09-18', '2026-09-20'],
  providerId: 'chat', model: 'dialogue', organizerProviderId: 'organize', organizerModel: 'summary',
  reviewTemperature: 0.2, providerOverride: true, busy: false, ready: false,
  historicalFailures: [{ day: '2026-09-18', stage: '事件观察', reason: 'HTTP 402' }],
  recentAttempts: [], blockers: ['模型通道已暂停'] };
const sandbox = { $: id => nodes[id], document: { createElement: () => new Element() },
  encodeURIComponent, showSection: async () => {}, loadFailures: async () => {}, logLine: () => {},
  alert: message => { lastAlert = message; },
  api: async (url, method, body) => {
    if (url.startsWith('/memory/daily-status?')) return structuredClone(status);
    if (url === '/providers/review-settings') {
      assert.equal(method, 'PUT');
      settingsWrites++;
      return { temperature: body.temperature };
    }
    assert.equal(url, '/memory/daily-run');
    assert.equal(method, 'POST');
    assert.deepEqual(JSON.parse(JSON.stringify(body)), status.periodReviewPending ?
      { day: '2026-09-20', periodOnly: true } : { day: '2026-09-20' });
    posts++;
    status = { ...status, busy: true, ready: false };
    return { days: status.days, periodReviewPending: status.periodReviewPending, message: '历史优先' };
  }
};
vm.createContext(sandbox);
vm.runInContext(html.slice(start, end), sandbox);
const settingsStart = html.indexOf('  async function saveReviewSettings()');
const settingsEnd = html.indexOf('  async function useModel(', settingsStart);
assert.ok(settingsStart >= 0 && settingsEnd > settingsStart);
vm.runInContext(html.slice(settingsStart, settingsEnd), sandbox);
(async () => {
  await sandbox.runDaily();
  assert.equal(posts, 0, '检查不能直接启动付费构建');
  assert.equal(nodes.dailyStart.disabled, true);
  assert.match(nodes.dailyPreflight.children.map(x => x.textContent).join('\n'), /2026-09-18.*402/);
  assert.match(nodes.dailyPreflight.children.map(x => x.textContent).join('\n'), /筛选、排序和身份卡：chat \/ dialogue/);
  assert.match(nodes.dailyPreflight.children.map(x => x.textContent).join('\n'), /总结整理：organize \/ summary/);
  assert.match(nodes.dailyPreflight.children.map(x => x.textContent).join('\n'), /判断温度：0\.2/);
  assert.match(nodes.dailyPreflight.children.map(x => x.textContent).join('\n'), /服务器环境变量覆盖/);
  await sandbox.startDailyPlan();
  assert.equal(posts, 0, '存在阻塞时不能提交');
  status.pendingReviews = [{ day: '2026-09-19', reason: '我们的关系待整理' }];
  status.recentAttempts = [{ day: '2026-09-19', status: 'pending', stage: '归档收尾', reason: '我们的关系待整理' }];
  await sandbox.inspectDaily();
  assert.match(nodes.dailyPreflight.children.map(x => x.textContent).join('\n'), /派生内容待整理/);
  assert.doesNotMatch(nodes.dailyPreflight.children.map(x => x.textContent).join('\n'), /事件与认知已完成|undefined/);
  assert.match(nodes.dailyPreflight.children.map(x => x.textContent).join('\n'), /部分完成，待整理/);
  assert.equal(posts, 0, '展示待整理状态不能自动收费重试');
  status.pendingReviews[0].stage = '细节待整理';
  status.recentAttempts[0].status = 'waiting';
  await sandbox.inspectDaily();
  assert.match(nodes.dailyPreflight.children.map(x => x.textContent).join('\n'), /细节待整理/);
  assert.match(nodes.dailyPreflight.children.map(x => x.textContent).join('\n'), /等待前置任务/);
  status.recentAttempts[0].status = 'deferred';
  await sandbox.inspectDaily();
  assert.match(nodes.dailyPreflight.children.map(x => x.textContent).join('\n'), /部分完成，待整理/);
  assert.equal(posts, 0, '等待或退避不自动启动付费构建');
  status = { ...status, blockers: [], ready: true };
  await sandbox.inspectDaily();
  assert.equal(nodes.dailyStart.disabled, false);
  nodes.reviewTemperature.value = '0';
  await sandbox.saveReviewSettings();
  assert.equal(settingsWrites, 1, '零温度也必须保存');
  assert.equal(nodes.dailyStart.disabled, true, '修改复盘设置使旧构建计划失效');
  assert.equal(posts, 0, '保存设置不能启动收费构建');
  for (const value of ['', '1.6', '-1', 'NaN']) {
    nodes.reviewTemperature.value = value;
    await sandbox.saveReviewSettings();
    assert.match(lastAlert, /0～1/);
  }
  assert.equal(settingsWrites, 1, '非法温度不能发送到服务器');
  sandbox.invalidateDailyPlan();
  await sandbox.startDailyPlan();
  assert.equal(posts, 0, '改日期使旧检查失效');
  await sandbox.inspectDaily();
  await sandbox.startDailyPlan();
  assert.equal(posts, 1);
  status = { ...status, days: [], historicalFailures: [], pendingReviews: [], busy: false, ready: false,
    periodReviewPending: true, blockers: ['周、月复盘暂停'] };
  await sandbox.inspectDaily();
  assert.match(nodes.dailyPreflight.children.map(x => x.textContent).join('\n'), /周、月复盘有待续做/);
  assert.equal(nodes.dailyStart.textContent, '继续周、月复盘');
  await sandbox.startDailyPlan();
  assert.equal(posts, 1, '保留周、月复盘暂停保护');
  status = { ...status, blockers: [], ready: true };
  await sandbox.inspectDaily();
  assert.equal(nodes.dailyStart.disabled, false);
  await sandbox.startDailyPlan();
  assert.equal(posts, 2, '显式续做只启动周期复盘');
  assert.equal(nodes.dailyStart.disabled, true, '执行期间防止重复提交');
  await sandbox.startDailyPlan();
  assert.equal(posts, 2);
  console.log('Daily build UI checks passed: inspect first, blockers, explicit start and stale-plan invalidation.');
})().catch(error => { console.error(error); process.exitCode = 1; });
