using System.Text.Json;
using FTMS.Application;
using FTMS.Domain;
using Microsoft.Web.WebView2.Wpf;
using Microsoft.Web.WebView2.Core;
namespace FTMS.Desktop;

public sealed class WebViewFtmsClient(WebView2 webView, string ftmsUrl) : IFtmsClient
{
    private readonly WebViewLoginRecovery _loginRecovery = new(webView, new Uri(ftmsUrl));
    private readonly SemaphoreSlim _identityLock = new(1, 1);
    private CurrentUserIdentity? _currentUser;
    private int _identityGeneration;

    internal event Action<LoginRecoveryStatus>? LoginRecoveryStatusChanged
    {
        add => _loginRecovery.StatusChanged += value;
        remove => _loginRecovery.StatusChanged -= value;
    }

    public async Task<bool> IsAuthenticatedAsync(CancellationToken cancellationToken)
    {
        var uri = await webView.Dispatcher.InvokeAsync(() => webView.Source).Task.WaitAsync(cancellationToken);
        if (uri is null || !WebViewLoginRecovery.IsFtmsIhubUri(uri))
        {
            InvalidateCurrentUser();
            return false;
        }

        if (await _loginRecovery.IsLoginDocumentAsync(cancellationToken))
        {
            InvalidateCurrentUser();
            return false;
        }

        if (await GetCurrentUserAsync(cancellationToken) is not null) return true;
        InvalidateCurrentUser();
        return false;
    }

    public async Task<CurrentUserIdentity?> GetCurrentUserAsync(CancellationToken cancellationToken)
    {
        if (_currentUser is not null) return _currentUser;
        await _identityLock.WaitAsync(cancellationToken);
        try
        {
            if (_currentUser is not null) return _currentUser;
            var generation = _identityGeneration;
            foreach (var delay in new[] { TimeSpan.Zero, TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(750) })
            {
                if (delay > TimeSpan.Zero) await Task.Delay(delay, cancellationToken);
                var json = await ExecuteJsonStringAsync(CurrentUserScript);
                var identity = DeserializeCurrentUser(json);
                if (identity is not null)
                {
                    if (generation == _identityGeneration) _currentUser = identity;
                    return generation == _identityGeneration ? identity : null;
                }
            }

            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                var asyncJson = await ExecuteAsyncJsonStringAsync(CurrentUserAsyncScript, timeout.Token);
                var asyncIdentity = DeserializeCurrentUser(asyncJson);
                if (asyncIdentity is not null)
                {
                    if (generation == _identityGeneration) _currentUser = asyncIdentity;
                    return generation == _identityGeneration ? asyncIdentity : null;
                }
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested) { }

            return null;
        }
        finally { _identityLock.Release(); }
    }

    public Task<IReadOnlyList<TicketSnapshot>> GetTicketsAsync(CancellationToken cancellationToken) =>
        GetTicketsAsync(includeHistory: false, cancellationToken);

    public async Task<IReadOnlyList<TicketSnapshot>> GetTicketsAsync(bool includeHistory, CancellationToken cancellationToken)
    {
        var script = BuildTicketsScript(includeActive: true, includeHistory: includeHistory);
        return await ExecuteTicketsQueryAsync(script, cancellationToken);
    }

    public async Task<IReadOnlyList<TicketSnapshot>> GetClosedTicketsAsync(CancellationToken cancellationToken)
    {
        var script = BuildTicketsScript(includeActive: false, includeHistory: true);
        return await ExecuteTicketsQueryAsync(script, cancellationToken);
    }

    private async Task<IReadOnlyList<TicketSnapshot>> ExecuteTicketsQueryAsync(string script, CancellationToken cancellationToken)
    {
        var json = await ExecuteAsyncJsonStringAsync(script, cancellationToken);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind == JsonValueKind.String)
        {
            using var nested = JsonDocument.Parse(root.GetString() ?? "null");
            root = nested.RootElement.Clone();
        }
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out var error))
        {
            var message = error.GetString() ?? "Không thể đọc API FTMS";
            if (IsAuthenticationError(message))
            {
                InvalidateCurrentUser();
                throw new UnauthorizedAccessException(message);
            }
            throw new InvalidOperationException(message);
        }
        return DeserializeTickets(root.GetRawText());
    }

    private static string BuildTicketsScript(bool includeActive, bool includeHistory)
    {
        var activeFlag = includeActive ? "true" : "false";
        var historyFlag = includeHistory ? "true" : "false";
        return $$"""
            (async () => {
              const unwrap = (value, depth = 0, allowEmptyArray = depth === 0) => {
                if (depth > 8 || value == null) return { found: false, rows: [] };
                if (Array.isArray(value)) return {
                  found: allowEmptyArray || value.some(x => x && typeof x === 'object'),
                  rows: value
                };
                if (typeof value === 'string') {
                  try { return unwrap(JSON.parse(value), depth + 1, allowEmptyArray); }
                  catch { return { found: false, rows: [] }; }
                }
                if (typeof value !== 'object') return { found: false, rows: [] };
                for (const key of ['data','Data','rows','Rows','items','Items','result','Result']) {
                  if (!Object.prototype.hasOwnProperty.call(value, key)) continue;
                  const result = unwrap(value[key], depth + 1, true);
                  if (result.found) return result;
                }
                for (const child of Object.values(value)) {
                  const result = unwrap(child, depth + 1, false);
                  if (result.found) return result;
                }
                return { found: false, rows: [] };
              };
              const apiMessage = payload => {
                if (!payload || typeof payload !== 'object' || Array.isArray(payload)) return '';
                const value = payload.message ?? payload.Message ?? payload.error ?? payload.Error ??
                  payload.errorMessage ?? payload.ErrorMessage ?? payload.exceptionMessage ?? payload.ExceptionMessage;
                if (value && typeof value === 'object')
                  return String(value.value ?? value.Value ?? value.message ?? value.Message ?? JSON.stringify(value));
                return value == null ? '' : String(value);
              };
              const apiError = payload => {
                if (!payload || typeof payload !== 'object' || Array.isArray(payload)) return '';
                const explicitError = payload.error ?? payload.Error ?? payload.errorMessage ?? payload.ErrorMessage ??
                  payload.exceptionMessage ?? payload.ExceptionMessage;
                const flag = payload.success ?? payload.Success ?? payload.status ?? payload.Status;
                const failed = flag === false || flag === 0 || /^(false|fail|failed|error)$/i.test(String(flag ?? ''));
                const hasError = explicitError != null && explicitError !== false && explicitError !== 0 &&
                  !/^(|false|0)$/i.test(String(explicitError).trim());
                const message = apiMessage(payload);
                const knownError = /không có dữ liệu trả về từ api|có lỗi xảy ra|đăng nhập|\blogin\b|authentication|exception|\berror\b|thất bại/i.test(message);
                if (!hasError && !failed && !knownError) return '';
                return message || 'FTMS API báo lỗi';
              };
              const readPayload = async response => {
                const text = await response.text();
                try { return JSON.parse(text); }
                catch {
                  if (/\/id\/login|\/adfs\/|login-method|đăng nhập - FTI Management System/i.test(text))
                    throw new Error('FTMS API HTTP 401');
                  throw new Error('FTMS API trả về dữ liệu không hợp lệ');
                }
              };
              const pick = (row, ...keys) => {
                for (const key of keys) if (row?.[key] !== undefined && row[key] !== null && row[key] !== '') return row[key];
                return null;
              };
              const statusMap = { 'mới': 0, 'tạo mới': 0, 'new': 0, 'phân công': 1, 'assigned': 1,
                'đang thực hiện': 2, 'in progress': 2, 'hoàn thành': 3, 'completed': 3,
                'tạm ngưng': 4, 'paused': 4, 'đóng': 5, 'đã đóng': 5, 'closed': 5,
                'hủy': 7, 'đã hủy': 7, 'cancelled': 7, 'không xử lý': 8 };
              const claimIdOf = row => pick(row, 'assignId','assignID','assignmentId','AssignmentId','assignmentID',
                'requestAssignId','RequestAssignId','requestAssignID','strID','intID','requestID','RequestID','requestId',
                'id','Id','ID','ticketId','TicketId');
              const statusOf = row => {
                const raw = pick(row, 'status','Status','statusId','StatusId','STATUS_ID','STATUSID','statusID');
                const name = String(pick(row, 'statusName','StatusName','STATUS_NAME','statusText','StatusText') || '')
                  .trim().toLocaleLowerCase('vi-VN');
                const hasAssignee = numberOf(pick(row, 'staffId','StaffId','agentId','AgentId','ASSIGNEE_ID')) > 0;
                const resolveNumeric = value => {
                  if (value === 1 && hasAssignee && (name === 'đang thực hiện' || name === 'đang xử lý' || name === 'in progress'))
                    return 2;
                  return value;
                };
                if (typeof raw === 'number') return resolveNumeric(raw);
                if (raw && typeof raw === 'object') return resolveNumeric(Number(pick(raw, 'id','Id','value','Value') ?? 0));
                const numeric = Number(raw);
                if (raw !== null && raw !== '' && Number.isFinite(numeric)) return resolveNumeric(numeric);
                const fallbackName = name || String(raw || '').trim().toLocaleLowerCase('vi-VN');
                return statusMap[fallbackName] ?? 0;
              };
              const parseDateParts = (p1, p2, year, hour, minute, second) => {
                const num1 = Number(p1);
                const num2 = Number(p2);
                if (!num1 || !num2 || num1 > 31 || num2 > 31) return null;
                let day, month;
                if (num2 > 12) {
                  month = num1;
                  day = num2;
                } else if (num1 > 12) {
                  day = num1;
                  month = num2;
                } else {
                  day = num1;
                  month = num2;
                }
                if (month < 1 || month > 12 || day < 1 || day > 31) return null;
                const mm = String(month).padStart(2, '0');
                const dd = String(day).padStart(2, '0');
                const hh = String(hour || '00').padStart(2, '0');
                const mi = String(minute || '00').padStart(2, '0');
                const ss = String(second || '00').padStart(2, '0');
                return `${year}-${mm}-${dd}T${hh}:${mi}:${ss}+07:00`;
              };
              const dateOf = value => {
                if (value === null || value === undefined || value === '') return null;
                if (typeof value === 'number') {
                  const d = new Date(value);
                  return Number.isNaN(d.getTime()) ? null : d.toISOString();
                }
                if (typeof value === 'string') {
                  const s = value.trim();
                  if (!s) return null;
                  const dotNet = s.match(/^\/Date\((\d+)(?:[+-]\d+)?\)\/$/);
                  if (dotNet) {
                    const d = new Date(Number(dotNet[1]));
                    return Number.isNaN(d.getTime()) ? null : d.toISOString();
                  }
                  const dFirst = s.match(/^(\d{1,2})\/(\d{1,2})\/(\d{4})(?:\s+(\d{1,2}):(\d{2})(?::(\d{2}))?)?$/);
                  if (dFirst) {
                    const parsed = parseDateParts(dFirst[1], dFirst[2], dFirst[3], dFirst[4], dFirst[5], dFirst[6]);
                    if (parsed) return parsed;
                  }
                  const tFirst = s.match(/^(\d{1,2}):(\d{2})(?::(\d{2}))?\s*-?\s*(\d{1,2})\/(\d{1,2})\/(\d{4})$/);
                  if (tFirst) {
                    const parsed = parseDateParts(tFirst[4], tFirst[5], tFirst[6], tFirst[1], tFirst[2], tFirst[3]);
                    if (parsed) return parsed;
                  }
                  const iso = s.match(/^(\d{4})-(\d{2})-(\d{2})[T ](\d{2}):(\d{2})(?::(\d{2}))?(?:\.\d+)?(?:Z|([+-]\d{2}:?\d{2}))?$/);
                  if (iso) {
                    if (s.includes('Z') || iso[7]) {
                      const d = new Date(s);
                      return Number.isNaN(d.getTime()) ? null : d.toISOString();
                    }
                    return `${iso[1]}-${iso[2]}-${iso[3]}T${iso[4]}:${iso[5]}:${iso[6] || '00'}+07:00`;
                  }
                }
                const parsed = new Date(value);
                return Number.isNaN(parsed.getTime()) ? null : parsed.toISOString();
              };
              const numberOf = value => {
                if (value === null || value === undefined || value === '') return null;
                const parsed = Number(value);
                return Number.isFinite(parsed) ? parsed : null;
              };
              const isIgnoredSender = row => {
                const keys = ['mailPoster','MailPoster','posterEmail','PosterEmail','poster','Poster',
                  'senderEmail','SenderEmail','sender','Sender','emailFrom','EmailFrom','fromEmail','FromEmail',
                  'fromAddress','FromAddress','mailFrom','MailFrom'];
                const ignored = ['fti.sd02@fpt.com','ihub.akabot2','ducvm19@fpt.com'];
                return keys.some(key => ignored.some(value => String(row?.[key] || '').toLowerCase().includes(value)));
              };
              const emailOf = row => {
                if (isIgnoredSender(row)) return null;
                const extract = value => String(value || '').match(/[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}/ig) || [];
                const keys = ['mailPoster','MailPoster','posterEmail','PosterEmail','poster','Poster',
                  'senderEmail','SenderEmail','sender','Sender','emailFrom','EmailFrom','fromEmail','FromEmail',
                  'fromAddress','FromAddress','mailFrom','MailFrom'];
                const sender = keys.map(key => extract(row?.[key])[0]).find(Boolean) || null;
                return sender;
              };

              const fetchActiveGroup = async (strStatus, isMyTicket) => {
                const rows = [];
                const pageSize = 1000;
                for (let page = 1; page <= 5; page++) {
                  const body = new URLSearchParams({ take: String(pageSize), skip: String((page - 1) * pageSize),
                    page: String(page), pageSize: String(pageSize), search: '', isMyTicket: String(isMyTicket),
                    isAkabot: 'false', strStatus, strRegionID: '0,2,1', linkDeptId: '', alarmType: '0',
                    isSortByDate: 'true' });
                  const response = await fetch('/ihub/request/GetListRequestV12', {
                    method: 'POST',
                    credentials: 'same-origin',
                    headers: { 'Content-Type': 'application/x-www-form-urlencoded; charset=UTF-8',
                      'X-Requested-With': 'XMLHttpRequest' },
                    body: body.toString()
                  });
                  if (/\/id\/login|\/adfs\//i.test(new URL(response.url).pathname))
                    throw new Error('FTMS API HTTP 401');
                  if (!response.ok) throw new Error(`FTMS API HTTP ${response.status}`);
                  const payload = await readPayload(response);
                  const message = apiError(payload);
                  if (message) throw new Error(message);
                  const result = unwrap(payload);
                  if (!result.found)
                    throw new Error(apiMessage(payload) || 'FTMS API không trả về danh sách dữ liệu');
                  rows.push(...result.rows);
                  if (result.rows.length < pageSize) break;
                }
                return rows;
              };

              const fetchActive = async () => {
                const scopes = [
                  ['0,1,2,4', false],
                  ['0,1,2,3,4', true]
                ];
                const results = await Promise.allSettled(scopes.map(([statuses, mine]) =>
                  fetchActiveGroup(statuses, mine)));
                const rows = [];
                const errors = [];
                for (const result of results) {
                  if (result.status === 'fulfilled') {
                    rows.push(...result.value);
                  } else {
                    errors.push(String(result.reason?.message || result.reason || ''));
                  }
                }
                if (errors.length) throw new Error(errors.join('; ') || 'Không thể đọc đầy đủ danh sách ticket FTMS');

                const tickets = rows.map(row => ({
                  code: String(pick(row, 'code','Code','requestCode','RequestCode','REQUEST_CODE','REQUESTCODE','requestNo','RequestNo') || '').trim(),
                  status: statusOf(row),
                  title: pick(row, 'title','Title','subject','Subject','REQUEST_TITLE'),
                  createdAt: dateOf(pick(row, 'createDate','CreateDate','createdAt','CreatedAt','CREATE_DATE')),
                  updatedAt: dateOf(pick(row, 'updateDate','UpdateDate','updatedAt','UpdatedAt','modifyDate','ModifyDate','lastUpdate','LastUpdate')),
                  updatedBy: pick(row, 'updatedBy','UpdatedBy','updateBy','UpdateBy','modifiedBy','ModifiedBy','lastUpdateBy','LastUpdateBy','updateStaffName','UpdateStaffName','updater','Updater','modifyStaffName','ModifyStaffName','lastModifier','LastModifier'),
                  assigneeId: numberOf(pick(row, 'staffId','StaffId','agentId','AgentId','ASSIGNEE_ID')),
                  assigneeName: pick(row, 'agentName','AgentName','staffName','StaffName','assigneeName','AssigneeName'),
                  departmentId: numberOf(pick(row, 'deptId','DeptId','departmentId','DepartmentId','DEPARTMENT_ID')),
                  departmentName: pick(row, 'department','Department','departmentName','DepartmentName','deptName','DeptName'),
                  slaDeviationMinutes: numberOf(pick(row, 'slaDeviation','SlaDeviation','SLA_DEVIATION','slaDeviationMinutes','SlaDeviationMinutes')),
                  slaType: numberOf(pick(row, 'typeSLA','TypeSLA','typeSla','slaType','SlaType','SLA_TYPE')),
                  slaTimeMinutes: numberOf(pick(row, 'slaTime','SlaTime','SLA_TIME')),
                  lastResponseMinutes: numberOf(pick(row, 'lastResponseTime','LastResponseTime','LAST_RESPONSE_TIME')),
                  contractNumber: pick(row, 'contractNumber','ContractNumber','CONTRACT_NUMBER'),
                  requestCatalogName: pick(row, 'requestCatalogName','RequestCatalogName','caseCatalogName','CaseCatalogName'),
                  requestDetailCatalogName: pick(row, 'requestDetailCatalogName','RequestDetailCatalogName'),
                  customerName: pick(row, 'customerName','CustomerName'),
                  source: numberOf(pick(row, 'source','Source')),
                  requestLevel: numberOf(pick(row, 'requestLevel','RequestLevel')),
                  hasComplianceMetadata: true,
                  latestEmail: (() => {
                    if (isIgnoredSender(row)) return null;
                    const sender = emailOf(row);
                    const subject = pick(row, 'emailSubject','EmailSubject','title','Title','subject','Subject');
                    const content = pick(row, 'emailContent','EmailContent','contents','Contents','content','Content','description','Description','requestContent','RequestContent','body','Body','detail','Detail');
                    const sentAt = dateOf(pick(row, 'emailDate','EmailDate','sendDate','SendDate','sentAt','SentAt','createDate','CreateDate','createdAt','CreatedAt'));
                    if (!sentAt) return null;
                    const body = content ? String(content).trim() : null;
                    const poster = pick(row, 'mailPoster','MailPoster','posterEmail','PosterEmail','poster','Poster','createBy','CreateBy','creator','Creator','sender','Sender');
                    const effectiveSender = sender || (body ? (poster ? String(poster).trim() : 'FTMS Web') : null);
                    if (!effectiveSender) return null;
                    return { id: String(pick(row, 'emailHistoryId','EmailHistoryId','emailId','EmailId','id','Id') || ''),
                      sentAt, from: String(effectiveSender).trim(), subject, body };
                  })()
                })).filter(x => x.code && x.status !== null);

                const completeness = ticket => [ticket.title, ticket.assigneeId, ticket.assigneeName,
                  ticket.departmentId, ticket.departmentName, ticket.latestEmail].filter(Boolean).length;
                const byCode = new Map();
                for (const ticket of tickets) {
                  const key = ticket.code.toLocaleUpperCase('vi-VN');
                  const current = byCode.get(key);
                  const candidateTime = ticket.updatedAt ? new Date(ticket.updatedAt).getTime() : Number.NEGATIVE_INFINITY;
                  const currentTime = current?.updatedAt ? new Date(current.updatedAt).getTime() : Number.NEGATIVE_INFINITY;
                  if (!current || candidateTime > currentTime ||
                      candidateTime === currentTime && completeness(ticket) > completeness(current))
                    byCode.set(key, ticket);
                }

                if (!globalThis.__ftmsTicketCache) globalThis.__ftmsTicketCache = new Map();
                for (const row of rows) {
                  const rowCode = String(pick(row, 'code','Code','requestCode','RequestCode','REQUEST_CODE','REQUESTCODE','requestNo','RequestNo') || '').trim();
                  const rowClaimId = claimIdOf(row);
                  if (rowCode && rowClaimId) {
                    globalThis.__ftmsTicketCache.set(rowCode.toLocaleUpperCase('vi-VN'), {
                      id: String(rowClaimId).trim(),
                      status: statusOf(row),
                      owner: numberOf(pick(row, 'staffId','StaffId','agentId','AgentId','assigneeId','AssigneeId','ASSIGNEE_ID'))
                    });
                  }
                }

                return Array.from(byCode.values());
              };

              const fetchHistory = async () => {
                const userDept = (typeof globalThis.UserDept !== 'undefined' && globalThis.UserDept !== null && String(globalThis.UserDept).trim() !== '' && String(globalThis.UserDept) !== '0')
                  ? String(globalThis.UserDept)
                  : '-1';
                const vietnamDate = offsetDays => {
                  const date = new Date(Date.now() + (7 * 60 * 60 * 1000) + offsetDays * 86400000);
                  return `${String(date.getUTCMonth() + 1).padStart(2, '0')}/${String(date.getUTCDate()).padStart(2, '0')}/${date.getUTCFullYear()}`;
                };

                const fetchStatusHistory = async (historyStatus) => {
                  const list = [];
                  const seenPageKeys = new Set();
                  for (let page = 1; page <= 1; page++) {
                    const historyParams = new URLSearchParams({
                      searchData: JSON.stringify({ search: '', source: '-1', departmentId: userDept, staffId: '-1',
                        serviceTypeGroup: '-1', serviceType: '-1', requestLevel: '-1', status: historyStatus }),
                      fromDate: vietnamDate(-1), toDate: vietnamDate(1), typeSearch: '0',
                      take: '500', skip: '0', page: '1', pageSize: '500'
                    });
                    const historyResponse = await fetch('/ihub/list/GetListHistoryRequestByType?' + historyParams.toString(), {
                      credentials: 'same-origin', headers: { 'X-Requested-With': 'XMLHttpRequest' }
                    });
                    if (/\/id\/login|\/adfs\//i.test(new URL(historyResponse.url).pathname))
                      throw new Error('FTMS history HTTP 401');
                    if (!historyResponse.ok) throw new Error(`FTMS history HTTP ${historyResponse.status}`);
                    const historyPayload = await readPayload(historyResponse);
                    const historyMessage = apiError(historyPayload);
                    if (historyMessage) throw new Error(historyMessage);
                    const historyPage = unwrap(historyPayload);
                    if (!historyPage.found)
                      throw new Error(apiMessage(historyPayload) || 'FTMS history JSON không có danh sách dữ liệu');
                    const historyRows = historyPage.rows;
                    if (!historyRows.length) break;
                    const pageKey = historyRows.map(row => String(pick(row, 'id','Id','code','Code','requestCode','RequestCode') || '')).join('|');
                    if (seenPageKeys.has(pageKey)) break;
                    seenPageKeys.add(pageKey);
                    for (const row of historyRows) {
                      const code = String(pick(row, 'code','Code','requestCode','RequestCode','REQUEST_CODE') || '').trim();
                      const explicitClosedAt = pick(row, 'closeDate','CloseDate','closedAt','ClosedAt','closedDate','ClosedDate',
                        'completionDate','CompletionDate');
                      const rowStatus = pick(row, 'status','Status','statusId','StatusId');
                      const rowStatusName = String(pick(row, 'statusName','StatusName','statusText','StatusText') || '')
                        .trim().toLocaleLowerCase('vi-VN');
                      const isClosedRow = explicitClosedAt || Number(rowStatus) === 5 ||
                        ['đóng','đã đóng','closed'].includes(rowStatusName);
                      const closedAt = isClosedRow ? dateOf(explicitClosedAt ??
                        pick(row, 'updateDate','UpdateDate','updatedAt','UpdatedAt')) : null;
                      if (!code || !closedAt) continue;
                      const closedByName = pick(row, 'closedByName','ClosedByName','closedBy','ClosedBy','userName','UserName',
                        'updatedBy','UpdatedBy','closeUserName','CloseUserName','staffName','StaffName','agentName','AgentName');
                      list.push({
                        code, status: 5,
                        title: pick(row, 'title','Title','subject','Subject','REQUEST_TITLE'),
                        createdAt: dateOf(pick(row, 'createDate','CreateDate','createdAt','CreatedAt','CREATE_DATE')),
                        updatedAt: closedAt, closedAt,
                        updatedBy: closedByName,
                        closedByUserId: numberOf(pick(row, 'closedByUserId','ClosedByUserId','closedById','ClosedById',
                          'closeUserId','CloseUserId','userId','UserId','USER_ID','staffId','StaffId','agentId','AgentId')),
                        closedByName,
                        assigneeId: numberOf(pick(row, 'agentId','AgentId','staffId','StaffId','assigneeId','AssigneeId','assignedStaffId','AssignedStaffId','ASSIGNEE_ID')),
                        assigneeName: pick(row, 'agentName','AgentName','staffName','StaffName','assigneeName','AssigneeName','assignedStaffName','AssignedStaffName'),
                        departmentId: numberOf(pick(row, 'departmentId','DepartmentId','deptId','DeptId')),
                        departmentName: pick(row, 'departmentName','DepartmentName','department','Department'),
                        slaDeviationMinutes: null, slaType: null
                      });
                    }
                    if (historyRows.length < 500) break;
                  }
                  return list;
                };

                const results = await Promise.allSettled(['6', '5'].map(fetchStatusHistory));
                const closed = [];
                const errors = [];
                for (let i = 0; i < results.length; i++) {
                  const r = results[i];
                  if (r.status === 'fulfilled') {
                    closed.push(...r.value);
                  } else {
                    errors.push(String(r.reason?.message || r.reason));
                  }
                }
                if (errors.length) {
                  throw new Error(errors.join('; ') || 'Không thể đọc đầy đủ lịch sử đóng ticket FTMS');
                }
                return closed;
              };

              let tickets = [];
              let closedTickets = [];
              try {
                if ({{activeFlag}}) {
                  tickets = await fetchActive();
                }
                if ({{historyFlag}}) {
                  try {
                    closedTickets = await fetchHistory();
                  } catch (historyErr) {
                    if (!{{activeFlag}}) {
                      const message = String(historyErr?.message || historyErr || '');
                      return JSON.stringify({ error: message.includes('401') ? 'FTMS history HTTP 401' : (message || 'Lỗi đọc lịch sử đóng ticket FTMS') });
                    }
                  }
                }
              } catch (error) {
                const message = String(error?.message || error || '');
                return JSON.stringify({ error: message.includes('401') ? 'FTMS API HTTP 401' : (message || 'Lỗi đọc danh sách ticket FTMS') });
              }

              if (!{{historyFlag}}) {
                return JSON.stringify({ data: tickets, count: tickets.length });
              }
              if (!{{activeFlag}}) {
                return JSON.stringify({ data: closedTickets, count: closedTickets.length });
              }

              // Prefer the newest authoritative representation. A newer active row means the ticket
              // was reopened; otherwise a validated close-history row must not be hidden by stale active data.
              const byCode = new Map();
              for (const ticket of tickets) {
                const key = ticket.code.toLocaleUpperCase('vi-VN');
                const current = byCode.get(key);
                if (!current || (!current.updatedAt && ticket.updatedAt) ||
                    (ticket.updatedAt && current.updatedAt && new Date(ticket.updatedAt) > new Date(current.updatedAt)))
                  byCode.set(key, ticket);
              }
              for (const ticket of closedTickets) {
                const key = ticket.code.toLocaleUpperCase('vi-VN');
                const current = byCode.get(key);
                const closedTime = new Date(ticket.closedAt).getTime();
                const currentTime = current?.updatedAt ? new Date(current.updatedAt).getTime() : Number.NEGATIVE_INFINITY;
                if (!current || current.status === 5 || closedTime >= currentTime) byCode.set(key, ticket);
              }
              const allTickets = Array.from(byCode.values());
              return JSON.stringify({ data: allTickets, count: allTickets.length });
            })()
            """;
    }

    public async Task<TicketClaimResult> ClaimTicketAsync(string ticketCode, long expectedUserId, CancellationToken cancellationToken)
    {
        var normalizedCode = ticketCode?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(normalizedCode))
            return new TicketClaimResult(TicketClaimStatus.NotFound, "Mã ticket không hợp lệ.");

        InvalidateCurrentUser();
        var identity = await GetCurrentUserAsync(cancellationToken);
        if (identity is null || identity.UserId <= 0)
            return new TicketClaimResult(TicketClaimStatus.AuthenticationRequired,
                "Phiên đăng nhập FTMS đã hết hạn.");

        var code = JsonSerializer.Serialize(normalizedCode);
        var fallbackUserId = identity.UserId;
        var fallbackUserName = JsonSerializer.Serialize(identity.UserName ?? string.Empty);
        var fallbackDeptId = JsonSerializer.Serialize(identity.DepartmentId?.ToString() ?? string.Empty);
        var fallbackDeptName = JsonSerializer.Serialize(identity.DepartmentName ?? string.Empty);
        var script = $$"""
            (async () => {
              const code = {{code}};
              const fallbackUserId = {{fallbackUserId}};
              const fallbackUserName = {{fallbackUserName}};
              const fallbackDeptId = {{fallbackDeptId}};
              const fallbackDeptName = {{fallbackDeptName}};
              const isCase = /^(CA|AL)/i.test(code);
              const listEndpoints = isCase
                ? ['/ihub/case/GetListCasesV12', '/ihub/case/GetListCasesRequest']
                : ['/ihub/request/GetListRequestV12'];
              const claimEndpoint = isCase ? '/ihub/Case/TakeAndAssignmentV12' : '/ihub/Request/TakeAndAssignmentV12';
              const unwrap = (value, depth = 0) => {
                if (depth > 8 || value == null) return [];
                if (Array.isArray(value)) return value;
                if (typeof value === 'string') {
                  try { return unwrap(JSON.parse(value), depth + 1); } catch { return []; }
                }
                if (typeof value !== 'object') return [];
                for (const key of ['data','Data','rows','Rows','items','Items','result','Result']) {
                  const rows = unwrap(value[key], depth + 1);
                  if (rows.length) return rows;
                }
                for (const child of Object.values(value)) {
                  const rows = unwrap(child, depth + 1);
                  if (rows.some(x => x && typeof x === 'object')) return rows;
                }
                return [];
              };
              const pick = (row, ...keys) => {
                for (const key of keys) if (row?.[key] !== undefined && row[key] !== null && row[key] !== '') return row[key];
                return null;
              };
              const numberOf = value => {
                const parsed = Number(value);
                return value === null || value === undefined || value === '' || !Number.isFinite(parsed) ? null : parsed;
              };
              const ticketCodeOf = row => String(pick(row, 'code','Code','requestCode','RequestCode','caseCode','CaseCode') || '').trim();
              const assigneeOf = row => numberOf(pick(row, 'staffId','StaffId','agentId','AgentId','assigneeId','AssigneeId','ASSIGNEE_ID'));
              const claimIdOf = row => pick(row, 'assignId','assignID','assignmentId','AssignmentId','assignmentID',
                'requestAssignId','RequestAssignId','requestAssignID','strID','intID','requestID','RequestID','requestId',
                'id','Id','ID','ticketId','TicketId');
              const statusOf = row => {
                const numeric = numberOf(pick(row, 'status','Status','statusId','StatusId','STATUS_ID'));
                if (numeric !== null) return numeric;
                const name = String(pick(row, 'statusName','StatusName','statusText','StatusText') || '')
                  .trim().toLocaleLowerCase('vi-VN');
                return { 'mới': 0, 'tạo mới': 0, 'new': 0, 'phân công': 1, 'assigned': 1,
                  'đang thực hiện': 2, 'đang xử lý': 2, 'in progress': 2,
                  'hoàn thành': 3, 'completed': 3, 'tạm ngưng': 4, 'paused': 4,
                  'đóng': 5, 'đã đóng': 5, 'closed': 5, 'hủy': 7, 'đã hủy': 7,
                  'cancelled': 7, 'không xử lý': 8 }[name] ?? null;
              };
              const findTicket = async () => {
                const body = new URLSearchParams({ take: '50', skip: '0', page: '1', pageSize: '50',
                  search: code, isMyTicket: '', isAkabot: '', strStatus: '', strRegionID: '', linkDeptId: '',
                  alarmType: '0', isSortByDate: '' });
                let hadSuccessfulResponse = false;
                let lastError = '';
                for (const endpoint of listEndpoints) {
                  try {
                    const response = await fetch(endpoint, {
                      method: 'POST', credentials: 'same-origin',
                      headers: { 'Content-Type': 'application/x-www-form-urlencoded; charset=UTF-8',
                        'X-Requested-With': 'XMLHttpRequest' }, body: body.toString()
                    });
                    if (/\/id\/login|\/adfs\//i.test(new URL(response.url).pathname))
                      return { authenticationRequired: true };
                    if (!response.ok) {
                      lastError = `${endpoint} HTTP ${response.status}`;
                      continue;
                    }
                    const rows = unwrap(await response.json());
                    hadSuccessfulResponse = true;
                    const row = rows.find(x =>
                      ticketCodeOf(x).toLocaleUpperCase('vi-VN') === code.toLocaleUpperCase('vi-VN'));
                    if (row) return { row };
                  } catch (error) { lastError = String(error); }
                }
                return hadSuccessfulResponse ? {} : { retryableFailure: true, error: lastError };
              };
              try {
                const liveUserId = Number(globalThis.userID);
                const activeUserId = Number.isInteger(liveUserId) && liveUserId > 0 ? liveUserId : fallbackUserId;
                const activeUserName = String(
                  typeof globalThis.Username !== 'undefined' && globalThis.Username !== null && String(globalThis.Username).trim() !== ''
                    ? globalThis.Username
                    : fallbackUserName
                ).trim();
                const activeDeptId = String(
                  typeof globalThis.UserDept !== 'undefined' && globalThis.UserDept !== null && String(globalThis.UserDept).trim() !== ''
                    ? globalThis.UserDept
                    : fallbackDeptId
                ).trim();
                const activeDeptName = String(
                  typeof globalThis.DepartmentName !== 'undefined' && globalThis.DepartmentName !== null && String(globalThis.DepartmentName).trim() !== ''
                    ? globalThis.DepartmentName
                    : fallbackDeptName
                ).trim();
                if (!Number.isInteger(activeUserId) || activeUserId <= 0)
                  return JSON.stringify({ status: 'AuthenticationRequired', message: 'Phiên đăng nhập FTMS đã hết hạn.' });

                let ticketId = '';
                let currentOwner = null;
                let currentStatus = null;

                const cached = globalThis.__ftmsTicketCache?.get(code.toLocaleUpperCase('vi-VN'));
                if (cached && cached.id) {
                  ticketId = cached.id;
                  currentOwner = cached.owner;
                  currentStatus = cached.status;
                }

                if (!ticketId) {
                  const grid = globalThis.jQuery?.('#list-grid').data('kendoGrid');
                  const gridRow = grid?.dataSource?.data()?.find(x =>
                    ticketCodeOf(x).toLocaleUpperCase('vi-VN') === code.toLocaleUpperCase('vi-VN'));
                  if (gridRow) {
                    ticketId = String(claimIdOf(gridRow) || '').trim();
                    currentOwner = assigneeOf(gridRow);
                    currentStatus = statusOf(gridRow);
                  }
                }

                if (!ticketId) {
                  let before = await findTicket();
                  if (before.authenticationRequired)
                    return JSON.stringify({ status: 'AuthenticationRequired', message: 'Phiên đăng nhập FTMS đã hết hạn.' });
                  if (before.retryableFailure)
                    return JSON.stringify({ status: 'RetryableFailure', message: before.error || 'Không đọc được danh sách FTMS.' });
                  if (before.row) {
                    ticketId = String(claimIdOf(before.row) || '').trim();
                    currentOwner = assigneeOf(before.row);
                    currentStatus = statusOf(before.row);
                  }
                }

                if (!ticketId)
                  return JSON.stringify({ status: 'NotFound', message: `Không tìm thấy ${code} trên FTMS.` });

                const alreadyOwnedInProgress = currentOwner === activeUserId && currentStatus === 2;
                if (currentOwner === activeUserId && !alreadyOwnedInProgress && currentStatus !== 0 && currentStatus !== 1)
                  return JSON.stringify({ status: 'AlreadyOwnedByCurrentUser', message: `${code} đã được nhận bởi tài khoản hiện tại.` });
                if (currentOwner && currentOwner !== activeUserId)
                  return JSON.stringify({ status: 'OwnedByAnotherUser', message: `${code} đã được người khác nhận.` });
                if ([5, 7, 8].includes(currentStatus))
                  return JSON.stringify({ status: 'NotClaimable', message: `${code} đã kết thúc, không thể nhận.` });

                if (!/^\d{1,20}$/.test(ticketId))
                  return JSON.stringify({ status: 'NotFound', message: `Không đọc được ID nhận hợp lệ của ${code}.` });

                const readAntiForgeryToken = root => String(
                  root?.querySelector('input[name="__RequestVerificationToken"], input[name="RequestVerificationToken"]')?.value ||
                  root?.querySelector('meta[name="__RequestVerificationToken"], meta[name="request-verification-token"], meta[name="csrf-token"]')?.getAttribute('content') || '').trim();
                let antiForgeryToken = readAntiForgeryToken(document) || globalThis.__ftmsCachedToken || '';
                if (!antiForgeryToken) {
                  try {
                    const homeResponse = await fetch('/ihub/', { credentials: 'same-origin', cache: 'no-store' });
                    if (/\/id\/login|\/adfs\//i.test(new URL(homeResponse.url).pathname))
                      return JSON.stringify({ status: 'AuthenticationRequired', message: 'Phiên đăng nhập FTMS đã hết hạn.' });
                    if (homeResponse.ok) {
                      const homeHtml = await homeResponse.text();
                      const homeDocument = new DOMParser().parseFromString(homeHtml, 'text/html');
                      antiForgeryToken = readAntiForgeryToken(homeDocument);
                    }
                  } catch { }
                }
                if (antiForgeryToken) globalThis.__ftmsCachedToken = antiForgeryToken;

                const body = new URLSearchParams();
                body.append('input[id_Ticket]', ticketId);
                body.append('input[creator]', activeUserName);
                body.append('input[staff_ID]', String(activeUserId));
                body.append('input[staffName]', activeUserName);
                body.append('input[departmentName]', activeDeptName);
                body.append('input[department_ID]', activeDeptId);
                body.append('input[createDate]', String(Date.now()));
                body.append('input[type]', '2');
                body.append('input[code]', code);
                body.append('input[ticketStatus]', '2');
                body.append('type', '2');
                if (antiForgeryToken) body.append('__RequestVerificationToken', antiForgeryToken);

                const headers = {
                  'Content-Type': 'application/x-www-form-urlencoded; charset=UTF-8',
                  'X-Requested-With': 'XMLHttpRequest'
                };
                if (antiForgeryToken) {
                  headers.Antiforgerykeyheader = antiForgeryToken;
                  headers.RequestVerificationToken = antiForgeryToken;
                  headers.__RequestVerificationToken = antiForgeryToken;
                }

                let serverAccepted = alreadyOwnedInProgress;
                let serverMessage = '';
                if (!alreadyOwnedInProgress) {
                  try {
                    const response = await fetch(claimEndpoint, {
                      method: 'POST', credentials: 'same-origin', cache: 'no-store',
                      headers, body: body.toString()
                    });
                    if (/\/id\/login|\/adfs\//i.test(new URL(response.url).pathname))
                      return JSON.stringify({ status: 'AuthenticationRequired', message: 'Phiên đăng nhập FTMS đã hết hạn.' });
                    const text = await response.text();
                    let parsed = null;
                    if (text) {
                      try { parsed = JSON.parse(text); }
                      catch { serverMessage = text.slice(0, 200); }
                    }
                    serverMessage = String(parsed?.message?.value ?? parsed?.message ?? parsed?.Message ??
                      parsed?.error ?? parsed?.Error ?? serverMessage);
                    serverAccepted = response.ok && Boolean(parsed &&
                      (parsed.result === true || parsed.result === 1 ||
                        /^(true|1)$/i.test(String(parsed.result ?? '')) ||
                        String(parsed.status ?? '').toLowerCase() === 'ok'));
                    if (!response.ok && !serverMessage) serverMessage = `FTMS HTTP ${response.status}`;
                  } catch (error) { serverMessage = String(error); }

                  if (!serverAccepted)
                    return JSON.stringify({ status: 'RetryableFailure',
                      message: serverMessage || `FTMS từ chối lệnh nhận ${code}.` });
                }

                if (!isCase) {
                  const changeStatusBody = new URLSearchParams({
                    deptId: activeDeptId,
                    staffId: String(activeUserId),
                    departmentName: activeDeptName,
                    staffName: activeUserName,
                    department: String(globalThis.Department || globalThis.DepartmentCode ||
                      globalThis.DeptCode || globalThis.UserDepartmentCode || ''),
                    status: '4',
                    reasonId: '',
                    statusChangeId: '2',
                    statusChangeNote: 'Hỗ trợ KH',
                    id: ticketId,
                    oldStatus: '2',
                    code,
                    type: '10'
                  });
                  if (antiForgeryToken) changeStatusBody.append('__RequestVerificationToken', antiForgeryToken);
                  let statusMessage = '';
                  try {
                    const statusResponse = await fetch('/ihub/Request/ChangeStatus', {
                      method: 'POST', credentials: 'same-origin', cache: 'no-store',
                      headers, body: changeStatusBody.toString()
                    });
                    if (/\/id\/login|\/adfs\//i.test(new URL(statusResponse.url).pathname))
                      return JSON.stringify({ status: 'RetryableFailure',
                        message: `Đã nhận ${code}, nhưng phiên FTMS hết hạn khi chuyển sang Pending Customer.` });
                    const statusText = await statusResponse.text();
                    let statusResult = null;
                    if (statusText) {
                      try { statusResult = JSON.parse(statusText); }
                      catch { statusMessage = statusText.slice(0, 200); }
                    }
                    statusMessage = String(statusResult?.message?.value ?? statusResult?.message ?? statusResult?.Message ??
                      statusResult?.error ?? statusResult?.Error ?? statusMessage);
                    const statusAccepted = statusResponse.ok && Boolean(statusResult &&
                      (Number(statusResult.code) === 200 || Number(statusResult.status) === 200 ||
                        statusResult.result === true || statusResult.result === 1 ||
                        /^(true|1)$/i.test(String(statusResult.result ?? '')) ||
                        statusResult.success === true || String(statusResult.status ?? '').toLowerCase() === 'ok' ||
                        /cập nhật thành công/i.test(statusMessage)));
                    if (!statusAccepted)
                      return JSON.stringify({ status: 'RetryableFailure',
                        message: statusMessage || `Đã nhận ${code}, nhưng FTMS từ chối chuyển sang Pending Customer.` });
                  } catch (error) {
                    return JSON.stringify({ status: 'RetryableFailure',
                      message: `Đã nhận ${code}, nhưng chưa chuyển được sang Pending Customer: ${String(error)}` });
                  }
                  globalThis.__ftmsTicketCache?.delete(code.toLocaleUpperCase('vi-VN'));
                  return JSON.stringify({ status: 'Claimed',
                    message: statusMessage || `Đã nhận ${code} và chuyển sang Tạm ngưng / Pending Customer (Hỗ trợ KH).` });
                }

                globalThis.__ftmsTicketCache?.delete(code.toLocaleUpperCase('vi-VN'));
                return JSON.stringify({ status: 'Claimed',
                  message: serverMessage || `Đã nhận ${code} trên FTMS.` });
              } catch (error) {
                return JSON.stringify({ status: 'RetryableFailure', message: String(error) });
              }
            })()
            """;
        var json = await ExecuteAsyncJsonStringAsync(script, cancellationToken);
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.String)
            {
                using var nested = JsonDocument.Parse(root.GetString() ?? "{}");
                root = nested.RootElement.Clone();
            }
            var statusText = root.TryGetProperty("status", out var statusValue) ? statusValue.GetString() : null;
            var message = root.TryGetProperty("message", out var messageValue) ? messageValue.GetString() : null;
            if (Enum.TryParse<TicketClaimStatus>(statusText, out var status))
                return new TicketClaimResult(status, message ?? "FTMS không trả về mô tả.");
        }
        catch (JsonException) { }
        return new TicketClaimResult(TicketClaimStatus.RetryableFailure, "Không đọc được kết quả nhận ticket từ FTMS.");
    }

    public async Task<TicketActionResult> PauseTicketAsync(string ticketCode, long expectedUserId, CancellationToken cancellationToken)
    {
        var normalizedCode = ticketCode?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(normalizedCode))
            return new TicketActionResult(TicketActionStatus.NotFound, "Mã ticket không hợp lệ.");

        if (normalizedCode.StartsWith("CA", StringComparison.OrdinalIgnoreCase) ||
            normalizedCode.StartsWith("AL", StringComparison.OrdinalIgnoreCase))
            return new TicketActionResult(TicketActionStatus.NotAllowed, "Case CA / Alarm AL không hỗ trợ Pending Customer.");

        var identity = await GetCurrentUserAsync(cancellationToken);
        if (identity?.UserId != expectedUserId)
            return new TicketActionResult(TicketActionStatus.AuthenticationRequired,
                "Tài khoản FTMS đang đăng nhập không khớp với tài khoản giám sát.");

        var code = JsonSerializer.Serialize(normalizedCode);
        var script = $$"""
            (async () => {
              const code = {{code}};
              const expectedUserId = {{expectedUserId}};
              const unwrap = (value, depth = 0) => {
                if (depth > 8 || value == null) return [];
                if (Array.isArray(value)) return value;
                if (typeof value === 'string') {
                  try { return unwrap(JSON.parse(value), depth + 1); } catch { return []; }
                }
                if (typeof value !== 'object') return [];
                for (const key of ['data','Data','rows','Rows','items','Items','result','Result']) {
                  const rows = unwrap(value[key], depth + 1);
                  if (rows.length) return rows;
                }
                for (const child of Object.values(value)) {
                  const rows = unwrap(child, depth + 1);
                  if (rows.some(x => x && typeof x === 'object')) return rows;
                }
                return [];
              };
              const pick = (row, ...keys) => {
                for (const key of keys) if (row?.[key] !== undefined && row[key] !== null && row[key] !== '') return row[key];
                return null;
              };
              const numberOf = value => {
                const parsed = Number(value);
                return value === null || value === undefined || value === '' || !Number.isFinite(parsed) ? null : parsed;
              };
              const ticketCodeOf = row => String(pick(row, 'code','Code','requestCode','RequestCode') || '').trim();
              const assigneeOf = row => numberOf(pick(row, 'staffId','StaffId','agentId','AgentId','assigneeId','AssigneeId','ASSIGNEE_ID'));
              const claimIdOf = row => pick(row, 'assignId','assignID','assignmentId','AssignmentId','assignmentID',
                'requestAssignId','RequestAssignId','requestAssignID','strID','intID','requestID','RequestID','requestId',
                'id','Id','ID','ticketId','TicketId');
              const statusOf = row => {
                const numeric = numberOf(pick(row, 'status','Status','statusId','StatusId','STATUS_ID'));
                if (numeric !== null) return numeric;
                const name = String(pick(row, 'statusName','StatusName','statusText','StatusText') || '')
                  .trim().toLocaleLowerCase('vi-VN');
                return { 'mới': 0, 'tạo mới': 0, 'new': 0, 'phân công': 1, 'assigned': 1,
                  'đang thực hiện': 2, 'đang xử lý': 2, 'in progress': 2,
                  'hoàn thành': 3, 'completed': 3, 'tạm ngưng': 4, 'paused': 4,
                  'đóng': 5, 'đã đóng': 5, 'closed': 5, 'hủy': 7, 'đã hủy': 7,
                  'cancelled': 7, 'không xử lý': 8 }[name] ?? null;
              };

              try {
                if (Number(globalThis.userID) !== expectedUserId || typeof globalThis.Username === 'undefined')
                  return JSON.stringify({ status: 'AuthenticationRequired', message: 'Phiên FTMS không đúng tài khoản.' });

                let ticketId = '';
                let currentOwner = null;
                let currentStatus = null;

                const cached = globalThis.__ftmsTicketCache?.get(code.toLocaleUpperCase('vi-VN'));
                if (cached && cached.id) {
                  ticketId = cached.id;
                  currentOwner = cached.owner;
                  currentStatus = cached.status;
                }

                if (!ticketId) {
                  const grid = globalThis.jQuery?.('#list-grid').data('kendoGrid');
                  const gridRow = grid?.dataSource?.data()?.find(x =>
                    ticketCodeOf(x).toLocaleUpperCase('vi-VN') === code.toLocaleUpperCase('vi-VN'));
                  if (gridRow) {
                    ticketId = String(claimIdOf(gridRow) || '').trim();
                    currentOwner = assigneeOf(gridRow);
                    currentStatus = statusOf(gridRow);
                  }
                }

                if (!ticketId) {
                  const body = new URLSearchParams({ take: '50', skip: '0', page: '1', pageSize: '50',
                    search: code, isMyTicket: '', isAkabot: '', strStatus: '', strRegionID: '', linkDeptId: '',
                    alarmType: '0', isSortByDate: '' });
                  try {
                    const response = await fetch('/ihub/request/GetListRequestV12', {
                      method: 'POST', credentials: 'same-origin',
                      headers: { 'Content-Type': 'application/x-www-form-urlencoded; charset=UTF-8',
                        'X-Requested-With': 'XMLHttpRequest' }, body: body.toString()
                    });
                    if (/\/id\/login|\/adfs\//i.test(new URL(response.url).pathname))
                      return JSON.stringify({ status: 'AuthenticationRequired', message: 'Phiên đăng nhập FTMS đã hết hạn.' });
                    if (response.ok) {
                      const rows = unwrap(await response.json());
                      const row = rows.find(x =>
                        ticketCodeOf(x).toLocaleUpperCase('vi-VN') === code.toLocaleUpperCase('vi-VN'));
                      if (row) {
                        ticketId = String(claimIdOf(row) || '').trim();
                        currentOwner = assigneeOf(row);
                        currentStatus = statusOf(row);
                      }
                    }
                  } catch (error) {
                    return JSON.stringify({ status: 'RetryableFailure', message: String(error) });
                  }
                }

                if (!ticketId)
                  return JSON.stringify({ status: 'NotFound', message: `Không tìm thấy ${code} trên FTMS.` });

                if (currentStatus === 4)
                  return JSON.stringify({ status: 'AlreadyInTargetState', message: `${code} đã ở trạng thái Tạm ngưng.` });

                if (currentOwner && currentOwner !== expectedUserId)
                  return JSON.stringify({ status: 'OwnedByAnotherUser', message: `${code} đang do người khác xử lý.` });

                if (currentStatus !== null && currentStatus !== 2)
                  return JSON.stringify({ status: 'NotAllowed', message: `${code} không ở trạng thái Đang thực hiện.` });

                if (!/^\d{1,20}$/.test(ticketId))
                  return JSON.stringify({ status: 'NotFound', message: `Không đọc được ID hợp lệ của ${code}.` });

                const readAntiForgeryToken = root => String(
                  root?.querySelector('input[name="__RequestVerificationToken"], input[name="RequestVerificationToken"]')?.value ||
                  root?.querySelector('meta[name="__RequestVerificationToken"], meta[name="request-verification-token"], meta[name="csrf-token"]')?.getAttribute('content') || '').trim();
                let antiForgeryToken = readAntiForgeryToken(document) || globalThis.__ftmsCachedToken || '';
                if (!antiForgeryToken) {
                  try {
                    const homeResponse = await fetch('/ihub/', { credentials: 'same-origin', cache: 'no-store' });
                    if (/\/id\/login|\/adfs\//i.test(new URL(homeResponse.url).pathname))
                      return JSON.stringify({ status: 'AuthenticationRequired', message: 'Phiên đăng nhập FTMS đã hết hạn.' });
                    if (homeResponse.ok) {
                      const homeHtml = await homeResponse.text();
                      const homeDocument = new DOMParser().parseFromString(homeHtml, 'text/html');
                      antiForgeryToken = readAntiForgeryToken(homeDocument);
                    }
                  } catch { }
                }
                if (antiForgeryToken) globalThis.__ftmsCachedToken = antiForgeryToken;

                const headers = {
                  'Content-Type': 'application/x-www-form-urlencoded; charset=UTF-8',
                  'X-Requested-With': 'XMLHttpRequest'
                };
                if (antiForgeryToken) {
                  headers.Antiforgerykeyheader = antiForgeryToken;
                  headers.RequestVerificationToken = antiForgeryToken;
                  headers.__RequestVerificationToken = antiForgeryToken;
                }

                const changeStatusBody = new URLSearchParams({
                  deptId: String(globalThis.UserDept || ''),
                  staffId: String(globalThis.userID),
                  departmentName: String(globalThis.DepartmentName || ''),
                  staffName: String(globalThis.Username),
                  department: String(globalThis.Department || globalThis.DepartmentCode ||
                    globalThis.DeptCode || globalThis.UserDepartmentCode || ''),
                  status: '4',
                  reasonId: '',
                  statusChangeId: '2',
                  statusChangeNote: 'Hỗ trợ KH',
                  id: ticketId,
                  oldStatus: '2',
                  code,
                  type: '10'
                });
                if (antiForgeryToken) changeStatusBody.append('__RequestVerificationToken', antiForgeryToken);

                let statusMessage = '';
                try {
                  const statusResponse = await fetch('/ihub/Request/ChangeStatus', {
                    method: 'POST', credentials: 'same-origin', cache: 'no-store',
                    headers, body: changeStatusBody.toString()
                  });
                  if (/\/id\/login|\/adfs\//i.test(new URL(statusResponse.url).pathname))
                    return JSON.stringify({ status: 'AuthenticationRequired',
                      message: 'Phiên FTMS hết hạn khi chuyển sang Pending Customer.' });
                  const statusText = await statusResponse.text();
                  let statusResult = null;
                  if (statusText) {
                    try { statusResult = JSON.parse(statusText); }
                    catch { statusMessage = statusText.slice(0, 200); }
                  }
                  statusMessage = String(statusResult?.message?.value ?? statusResult?.message ?? statusResult?.Message ??
                    statusResult?.error ?? statusResult?.Error ?? statusMessage);
                  const statusAccepted = statusResponse.ok && Boolean(statusResult &&
                    (Number(statusResult.code) === 200 || Number(statusResult.status) === 200 ||
                      statusResult.result === true || statusResult.result === 1 ||
                      /^(true|1)$/i.test(String(statusResult.result ?? '')) ||
                      statusResult.success === true || String(statusResult.status ?? '').toLowerCase() === 'ok' ||
                      /cập nhật thành công/i.test(statusMessage)));
                  if (!statusAccepted)
                    return JSON.stringify({ status: 'RetryableFailure',
                      message: statusMessage || `FTMS từ chối chuyển ${code} sang Pending Customer.` });
                } catch (error) {
                  return JSON.stringify({ status: 'RetryableFailure',
                    message: `Lỗi mạng khi chuyển sang Pending Customer: ${String(error)}` });
                }

                return JSON.stringify({ status: 'Success',
                  message: statusMessage || `Đã chuyển ${code} sang Tạm ngưng / Pending Customer (Hỗ trợ KH).` });
              } catch (error) {
                return JSON.stringify({ status: 'RetryableFailure', message: String(error) });
              }
            })()
            """;
        var json = await ExecuteAsyncJsonStringAsync(script, cancellationToken);
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.String)
            {
                using var nested = JsonDocument.Parse(root.GetString() ?? "{}");
                root = nested.RootElement.Clone();
            }
            var statusText = root.TryGetProperty("status", out var statusValue) ? statusValue.GetString() : null;
            var message = root.TryGetProperty("message", out var messageValue) ? messageValue.GetString() : null;
            if (Enum.TryParse<TicketActionStatus>(statusText, out var status))
                return new TicketActionResult(status, message ?? "FTMS không trả về mô tả.");
        }
        catch (JsonException) { }
        return new TicketActionResult(TicketActionStatus.RetryableFailure, "Không đọc được kết quả tạm ngưng từ FTMS.");
    }

    private async Task<IReadOnlyList<TicketSnapshot>> GetTicketsLegacyAsync(CancellationToken cancellationToken)
    {
        const string script = """
            (() => {
              const parseDateParts = (p1, p2, year, hour, minute, second) => {
                const num1 = Number(p1);
                const num2 = Number(p2);
                if (!num1 || !num2 || num1 > 31 || num2 > 31) return null;
                let day, month;
                if (num2 > 12) { month = num1; day = num2; }
                else if (num1 > 12) { day = num1; month = num2; }
                else { day = num1; month = num2; }
                if (month < 1 || month > 12 || day < 1 || day > 31) return null;
                return `${year}-${String(month).padStart(2,'0')}-${String(day).padStart(2,'0')}T${String(hour||'00').padStart(2,'0')}:${String(minute||'00').padStart(2,'0')}:${String(second||'00').padStart(2,'0')}+07:00`;
              };
              const parseViDate = s => {
                if (!s) return null;
                const clean = String(s).trim();
                const dFirst = clean.match(/^(\d{1,2})\/(\d{1,2})\/(\d{4})(?:\s+(\d{1,2}):(\d{2})(?::(\d{2}))?)?$/);
                if (dFirst) {
                  const parsed = parseDateParts(dFirst[1], dFirst[2], dFirst[3], dFirst[4], dFirst[5], dFirst[6]);
                  if (parsed) return parsed;
                }
                const tFirst = clean.match(/^(\d{1,2}):(\d{2})(?::(\d{2}))?\s*-?\s*(\d{1,2})\/(\d{1,2})\/(\d{4})$/);
                if (tFirst) {
                  const parsed = parseDateParts(tFirst[4], tFirst[5], tFirst[6], tFirst[1], tFirst[2], tFirst[3]);
                  if (parsed) return parsed;
                }
                const iso = clean.match(/^(\d{4})-(\d{2})-(\d{2})[T ](\d{2}):(\d{2})(?::(\d{2}))?/);
                if (iso) return `${iso[1]}-${iso[2]}-${iso[3]}T${iso[4]}:${iso[5]}:${iso[6]||'00'}+07:00`;
                return null;
              };
              const visibleCards = Array.from(document.querySelectorAll('#list-grid .card-list'));
              if (visibleCards.length) {
                const statusMap = { 'tạo mới': 0, 'mới': 0, 'phân công': 1, 'đang thực hiện': 2,
                  'hoàn thành': 3, 'tạm ngưng': 4, 'đóng': 5, 'đã đóng': 5, 'hủy': 7, 'không xử lý': 8 };
                const text = (root, selector) => root.querySelector(selector)?.textContent?.trim() || null;
                return JSON.stringify(visibleCards.map(card => {
                  const statusText = (text(card, '.ticket-status') || '').toLocaleLowerCase('vi-VN');
                  const createdText = text(card, '.ticket-create-time');
                  const createdAt = parseViDate(createdText);
                  return { code: text(card, '.ticket-code'), status: statusMap[statusText] ?? 0,
                    title: text(card, '.ticket-title'), createdAt, assigneeName: text(card, '.ticket-handler'),
                    departmentName: text(card, '.ticket-department'), slaDeviationMinutes: null, slaType: null };
                }).filter(x => x.code));
              }
              let result = null;
              try {
                const body = new URLSearchParams({ take: '500', skip: '0', page: '1', pageSize: '500',
                  search: '', isMyTicket: '', isAkabot: '', strStatus: '', strRegionID: '', linkDeptId: '',
                  alarmType: '0', isSortByDate: '' });
                const xhr = new XMLHttpRequest(); xhr.open('POST', '/ihub/request/GetListRequestV12', false);
                xhr.setRequestHeader('Content-Type', 'application/x-www-form-urlencoded; charset=UTF-8');
                xhr.send(body.toString());
                if (xhr.status >= 200 && xhr.status < 300) result = JSON.parse(xhr.responseText);
              } catch {}
              const findRows = (value, depth = 0) => {
                if (depth > 6 || value == null) return [];
                if (Array.isArray(value)) return value;
                if (typeof value === 'string') {
                  try { return findRows(JSON.parse(value), depth + 1); } catch { return []; }
                }
                if (typeof value !== 'object') return [];
                for (const key of ['data','Data','rows','Rows','items','Items','result','Result']) {
                  const rows = findRows(value[key], depth + 1);
                  if (rows.length) return rows;
                }
                for (const child of Object.values(value)) {
                  const rows = findRows(child, depth + 1);
                  if (rows.length && rows.some(x => x && typeof x === 'object' && ('code' in x || 'Code' in x))) return rows;
                }
                return [];
              };
              let rows = findRows(result);
              const cards = Array.from(document.querySelectorAll('#list-grid .card-list'));
              const hasTicketCode = rows.some(x => x && typeof x === 'object' &&
                (x.code || x.Code || x.requestCode || x.RequestCode || x.REQUEST_CODE || x.REQUESTCODE));
              if (cards.length || !hasTicketCode) {
                const statusMap = { 'tạo mới': 0, 'mới': 0, 'phân công': 1, 'đang thực hiện': 2,
                  'hoàn thành': 3, 'tạm ngưng': 4, 'đóng': 5, 'đã đóng': 5, 'hủy': 7, 'không xử lý': 8 };
                const text = (root, selector) => root.querySelector(selector)?.textContent?.trim() || null;
                rows = cards.map(card => {
                  const statusText = (text(card, '.ticket-status') || '').toLocaleLowerCase('vi-VN');
                  const createdText = text(card, '.ticket-create-time');
                  const createdAt = parseViDate(createdText);
                  return { code: text(card, '.ticket-code'), status: statusMap[statusText] ?? 0,
                    title: text(card, '.ticket-title'), createdAt, assigneeName: text(card, '.ticket-handler'),
                    departmentName: text(card, '.ticket-department'), slaDeviationMinutes: null, slaType: null };
                }).filter(x => x.code);
              }
              return JSON.stringify(rows.map(x => ({ code: x.code || x.Code || x.requestCode || x.RequestCode || x.REQUEST_CODE || x.REQUESTCODE,
                status: Number(x.status ?? x.Status ?? x.statusId ?? x.StatusId ?? x.STATUS_ID ?? 0),
                title: x.title || x.Title, createdAt: parseViDate(x.createDate || x.CreateDate) || x.createDate || x.CreateDate, assigneeId: x.staffId || x.StaffId,
                assigneeName: x.agentName || x.AgentName || x.staffName || x.StaffName,
                departmentId: x.deptId || x.DeptId, departmentName: x.department || x.Department,
                slaDeviationMinutes: x.slaDeviation ?? x.SlaDeviation, slaType: x.typeSLA ?? x.TypeSLA })));
            })()
            """;
        var json = await ExecuteJsonStringAsync(script);
        return DeserializeTickets(json);
    }

    public async Task<LatestEmail?> GetLatestEmailAsync(string ticketCode, CancellationToken cancellationToken)
    {
        var code = JsonSerializer.Serialize(ticketCode);
        var script = $$"""
            (async () => {
              const requestTimeoutMs = 2500;
              const controller = new AbortController();
              const timeoutId = setTimeout(() => controller.abort(), requestTimeoutMs);
              try {
                const parseDateParts = (p1, p2, year, hour, minute, second) => {
                  const num1 = Number(p1);
                  const num2 = Number(p2);
                  if (!num1 || !num2 || num1 > 31 || num2 > 31) return null;
                  let day, month;
                  if (num2 > 12) { month = num1; day = num2; }
                  else if (num1 > 12) { day = num1; month = num2; }
                  else { day = num1; month = num2; }
                  if (month < 1 || month > 12 || day < 1 || day > 31) return null;
                  return `${year}-${String(month).padStart(2,'0')}-${String(day).padStart(2,'0')}T${String(hour||'00').padStart(2,'0')}:${String(minute||'00').padStart(2,'0')}:${String(second||'00').padStart(2,'0')}+07:00`;
                };
                const parseMailDate = value => {
                  if (!value) return null;
                  const normalized = String(value).replace(/(\d{1,2})(?:st|nd|rd|th)\b/gi, '$1').trim();
                  const dotNet = normalized.match(/^\/Date\((\d+)(?:[+-]\d+)?\)\/$/);
                  if (dotNet) return new Date(Number(dotNet[1]));
                  const dFirst = normalized.match(/^(\d{1,2})\/(\d{1,2})\/(\d{4})(?:\s+(\d{1,2}):(\d{2})(?::(\d{2}))?)?$/);
                  if (dFirst) {
                    const iso = parseDateParts(dFirst[1], dFirst[2], dFirst[3], dFirst[4], dFirst[5], dFirst[6]);
                    if (iso) {
                      const parsed = new Date(iso);
                      if (!Number.isNaN(parsed.getTime())) return parsed;
                    }
                  }
                  const tFirst = normalized.match(/^(\d{1,2}):(\d{2})(?::(\d{2}))?\s*-?\s*(\d{1,2})\/(\d{1,2})\/(\d{4})$/);
                  if (tFirst) {
                    const iso = parseDateParts(tFirst[4], tFirst[5], tFirst[6], tFirst[1], tFirst[2], tFirst[3]);
                    if (iso) {
                      const parsed = new Date(iso);
                      if (!Number.isNaN(parsed.getTime())) return parsed;
                    }
                  }
                  const isoWithoutZone = normalized.match(/^\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}(?::\d{2}(?:\.\d+)?)?$/);
                  const parsed = new Date(isoWithoutZone ? normalized.replace(' ', 'T') + '+07:00' : normalized);
                  return Number.isNaN(parsed.getTime()) ? null : parsed;
                };
                const emailAddress = value => String(value || '').match(/[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}/i)?.[0] || null;
                const ignoredSender = (...values) => ['fti.sd02@fpt.com','ihub.akabot2','ducvm19@fpt.com']
                  .some(ignored => values.some(value => String(value || '').toLowerCase().includes(ignored)));
                const automatedReceipt = body => {
                  const latest = String(body || '').split(/<hr\b|-----Original Message-----|From:\s*.{0,200}?\b(?:Sent|Date):/i)[0];
                  const text = latest.replace(/<[^>]+>/g, ' ').normalize('NFD')
                    .replace(/[\u0300-\u036f]/g, '').toLowerCase();
                  return (text.includes('thong tin yeu cau ho tro') && text.includes('da duoc tiep nhan')) ||
                    (text.includes('thong tin ho tro') && text.includes('ky thuat se kiem tra va phan hoi')) ||
                    text.includes('itsm - phong ho tro khach hang') || text.includes('tong dai 1900 6973');
                };
                const unwrapRows = (value, depth = 0) => {
                  if (depth > 6 || value == null) return [];
                  if (Array.isArray(value)) return value;
                  if (typeof value === 'string') {
                    try { return unwrapRows(JSON.parse(value), depth + 1); } catch { return []; }
                  }
                  if (typeof value !== 'object') return [];
                  for (const key of ['Data','data','Rows','rows','Items','items','Result','result','list','List']) {
                    const rows = unwrapRows(value[key], depth + 1);
                    if (rows.length) return rows;
                  }
                  return [];
                };
                const isTruncated = text => {
                  const s = String(text || '').trim();
                  if (!s || /\.{3}$/.test(s) || /…$/.test(s) || /&nb\.{3}$/i.test(s) || /&nb…$/i.test(s)) return true;
                  const compact = s.replace(/\s+/g, ' ').replace(/[.!,:;]+$/g, '').trim();
                  return compact.length <= 80 && /^(?:dear|hi|hello|chao|chào|xin chao|xin chào)\s+\S+(?:\s+\S+){0,5}$/i.test(compact);
                };
                const readMailFile = async fileId => {
                  if (!fileId) return '';
                  const cleanId = String(fileId).trim();
                  let response = null;
                  try {
                    response = await fetch('/ihub/email/ReadMailFromFile?fileId=' + encodeURIComponent(cleanId), {
                      credentials: 'same-origin', signal: controller.signal,
                      headers: { 'X-Requested-With': 'XMLHttpRequest' }
                    });
                  } catch (error) {
                    if (error?.name === 'AbortError') throw error;
                  }
                  if (!response?.ok) {
                    response = await fetch('/ihub/email/ReadMailFromFile?fileId=' + encodeURIComponent(cleanId) + '&storage=2', {
                      credentials: 'same-origin', signal: controller.signal,
                      headers: { 'X-Requested-With': 'XMLHttpRequest' }
                    });
                  }
                  if (!response.ok) throw new Error(`FTMS email body HTTP ${response.status}`);
                  let text = await response.text();
                  if (!text) return '';
                  try {
                    const parsed = JSON.parse(text);
                    if (typeof parsed === 'string') text = parsed;
                    else if (parsed && typeof parsed === 'object') {
                      text = parsed.contents || parsed.Contents || parsed.content || parsed.Content ||
                             parsed.body || parsed.Body || parsed.html || parsed.Html ||
                             (typeof parsed.data === 'string' ? parsed.data : parsed.data?.content || parsed.data?.body || parsed.data?.contents) ||
                             (typeof parsed.Data === 'string' ? parsed.Data : parsed.Data?.Content || parsed.Data?.Body || parsed.Data?.Contents) ||
                             text;
                    }
                  } catch {}
                  const str = String(text || '').trim();
                  return str && str !== '[object Object]' ? str : '';
                };
                const extractFileId = obj => {
                  if (!obj) return null;
                  const normalized = Object.fromEntries(Object.entries(obj || {}).map(([k, v]) => [k.replace(/[^a-z0-9]/gi, '').toLowerCase(), v]));
                  const keys = ['fileid', 'file_id', 'emailfileid', 'email_file_id', 'attachfileid', 'attach_file_id',
                    'strfileid', 'sourcefileid', 'mailfileguid', 'emailfileguid', 'fileguid', 'fileuuid', 'uuid', 'guid', 'file'];
                  for (const key of keys) {
                    const val = normalized[key.replace(/[^a-z0-9]/gi, '').toLowerCase()];
                    if (val !== undefined && val !== null && String(val).trim()) return String(val).trim();
                  }
                  if (obj.contentFile && typeof obj.contentFile === 'object') {
                    const nested = extractFileId(obj.contentFile);
                    if (nested) return nested;
                  }
                  if (typeof obj.recipients === 'string') {
                    try {
                      const parsed = JSON.parse(obj.recipients);
                      const nested = extractFileId(parsed);
                      if (nested) return nested;
                    } catch {}
                  }
                  for (const [k, v] of Object.entries(obj)) {
                    if (typeof v === 'string') {
                      const m = v.match(/[?&]fileId=([^&#\s]+)/i);
                      if (m) return decodeURIComponent(m[1]).trim();
                    }
                  }
                  return null;
                };

                // FTMS expects jQuery's default form encoding rather than JSON.
                let historySucceeded = false;
                const historyResponse = await fetch('/ihub/Email/GetEmailByCode', {
                  method: 'POST',
                  credentials: 'same-origin', signal: controller.signal,
                  headers: { 'Content-Type': 'application/x-www-form-urlencoded; charset=UTF-8',
                    'X-Requested-With': 'XMLHttpRequest' },
                  body: new URLSearchParams({ code: {{code}} }).toString()
                });
                if (historyResponse.ok) {
                  historySucceeded = true;
                  let history = unwrapRows(await historyResponse.json());
                  if (history.length) {
                    const normalizedHistory = history.map(mail => ({
                      mail,
                      fields: Object.fromEntries(Object.entries(mail || {}).map(([key, value]) =>
                        [key.replace(/[^a-z0-9]/gi, '').toLowerCase(), value]))
                    }));
                    const field = (fields, ...names) => {
                      for (const name of names) {
                        const value = fields[name.replace(/[^a-z0-9]/gi, '').toLowerCase()];
                        if (value !== undefined && value !== null && value !== '') return value;
                      }
                      return null;
                    };
                    const sentAtValue = (mail, fields) => field(fields,
                      'lasttimeresponse', 'lastresponsetime', 'timeresponse', 'responsetime',
                      'senddate', 'sentdate', 'emaildate', 'createdate', 'createddate', 'date', 'sentat') ||
                      Object.entries(mail || {}).find(([key, fieldValue]) =>
                        /(?:date|time|sent|send|created)/i.test(key) && fieldValue)?.[1];
                    normalizedHistory.sort((a, b) => {
                      const leftTime = parseMailDate(sentAtValue(a.mail, a.fields))?.getTime() || 0;
                      const rightTime = parseMailDate(sentAtValue(b.mail, b.fields))?.getTime() || 0;
                      const leftId = Number(field(a.fields, 'id', 'emailhistoryid', 'maxeh')) || 0;
                      const rightId = Number(field(b.fields, 'id', 'emailhistoryid', 'maxeh')) || 0;
                      return rightTime - leftTime || rightId - leftId;
                    });
                    for (const { mail, fields } of normalizedHistory) {
                      const mailField = (...names) => field(fields, ...names);
                      const emailId = mailField('id', 'emailhistoryid', 'maxeh');
                      const fileId = extractFileId(mail);
                      let body = '';
                      if (fileId) body = await readMailFile(fileId);
                      if (!body) body = mailField('contents', 'content', 'body', 'description', 'requestcontent', 'detail') || '';
                      let sender = [mailField('mailposter', 'posteremail', 'poster', 'senderemail', 'sender',
                        'emailfrom', 'fromemail', 'fromaddress', 'mailfrom', 'from')].map(emailAddress).find(Boolean);
                      if (!sender) {
                        const candidates = Object.entries(mail).flatMap(([key, value]) => {
                          if (!/(?:from|sender|poster)/i.test(key)) return [];
                          const emails = String(value || '').match(/[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}/ig) || [];
                          return emails.map(email => ({ key, email }));
                        });
                        sender = candidates[0]?.email || null;
                      }
                      if (ignoredSender(sender, mailField('poster', 'mailposter', 'sender', 'from')) ||
                          automatedReceipt(body)) continue;
                      const parsedDate = parseMailDate(sentAtValue(mail, fields));
                      const poster = mailField('mailposter', 'poster', 'sender', 'createby', 'creator');
                      const effectiveSender = sender || (body ? (poster ? String(poster).trim() : 'FTMS Web') : null);
                      if (!effectiveSender) continue;
                      return JSON.stringify({ id: String(emailId || fileId || ''),
                        sentAt: parsedDate?.toISOString() || null,
                        from: String(effectiveSender).trim(), subject: mailField('subject', 'emailsubject', 'title') || null, body });
                    }
                    // All email rows were deliberately excluded; the C88 fallback
                    // must not reintroduce an automated sender.
                    return JSON.stringify(null);
                  }
                }
                const form = new FormData(); form.append('id', 'C88'); form.append('body', JSON.stringify({ p_strCode: {{code}} }));
                const metaResponse = await fetch('/ihub/code/code', {
                  method: 'POST',
                  credentials: 'same-origin', signal: controller.signal,
                  headers: { 'X-Requested-With': 'XMLHttpRequest' },
                  body: form
                });
                if (!metaResponse.ok) {
                  if (historySucceeded) return JSON.stringify(null);
                  throw new Error(`FTMS email API HTTP ${historyResponse.status}; fallback HTTP ${metaResponse.status}`);
                }
                const meta = await metaResponse.json();
                const rows = unwrapRows(meta);
                if (!rows.length) return JSON.stringify(null);
                const historyValue = row => {
                  const normalized = Object.fromEntries(Object.entries(row).map(([key, value]) => [key.replace(/[^a-z0-9]/gi, '').toLowerCase(), value]));
                  const rawDate = normalized.lasttimeresponse || normalized.lastresponsetime || normalized.timeresponse ||
                    normalized.responsetime || normalized.senddate || normalized.sentdate || normalized.emaildate ||
                    normalized.createdate || normalized.createddate || normalized.date || normalized.sentat;
                  const parsed = parseMailDate(rawDate)?.getTime() || 0;
                  const rawId = normalized.maxeh || normalized.emailhistoryid || normalized.id || 0;
                  return { time: Number.isNaN(parsed) ? 0 : parsed, id: Number(rawId) || 0 };
                };
                const sortedRows = [...rows].sort((a, b) => {
                  const left = historyValue(a), right = historyValue(b);
                  return right.time - left.time || right.id - left.id;
                });
                for (const row of sortedRows) {
                  const normalized = Object.fromEntries(Object.entries(row).map(([key, value]) => [key.replace(/[^a-z0-9]/gi, '').toLowerCase(), value]));
                  const field = (...names) => {
                    for (const name of names) {
                      const value = normalized[name.replace(/[^a-z0-9]/gi, '').toLowerCase()];
                      if (value !== undefined && value !== null && value !== '') return value;
                    }
                    return null;
                  };
                  const emailId = field('MAX_EH', 'EMAIL_HISTORY_ID', 'ID');
                  const fileId = extractFileId(row);
                  let body = '';
                  if (fileId) body = await readMailFile(fileId);
                  if (!body) body = field('CONTENTS', 'CONTENT', 'BODY', 'DESCRIPTION', 'REQUEST_CONTENT', 'DETAIL') || '';
                  const rawSentAt = field('LAST_TIME_RESPONSE', 'LAST_RESPONSE_TIME', 'TIME_RESPONSE', 'RESPONSE_TIME',
                    'SEND_DATE', 'SENT_DATE', 'EMAIL_DATE', 'CREATE_DATE', 'CREATED_DATE', 'DATE', 'SENT_AT');
                  const parsedSentAt = parseMailDate(rawSentAt);
                  let sentAt = parsedSentAt?.toISOString() || null;
                  let sender = ['MAIL_POSTER', 'POSTER_EMAIL', 'POSTER', 'SENDER_EMAIL', 'SENDER',
                    'EMAIL_FROM', 'FROM_EMAIL', 'EMAILFROM', 'FROM_ADDRESS', 'FROMADDRESS', 'FROM']
                    .map(name => emailAddress(field(name))).find(Boolean);
                  if (!sender) {
                    const candidates = Object.entries(row).flatMap(([key, value]) => {
                      if (!/(?:from|sender|poster)/i.test(key)) return [];
                      const emails = String(value || '').match(/[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}/ig) || [];
                      return emails.map(email => ({ key, email }));
                    });
                    sender = candidates[0]?.email || null;
                  }
                  if (ignoredSender(sender, field('MAIL_POSTER','POSTER','SENDER','FROM')) || automatedReceipt(body)) continue;
                  const poster = field('MAIL_POSTER', 'POSTER', 'SENDER', 'CREATE_BY', 'CREATOR');
                  const effectiveSender = sender || (body ? (poster ? String(poster).trim() : 'FTMS Web') : null);
                  return JSON.stringify({ id: String(emailId || fileId || ''), sentAt,
                    from: effectiveSender ? String(effectiveSender).trim() : null, subject: field('SUBJECT', 'EMAIL_SUBJECT', 'TITLE') || null, body });
                }
                return JSON.stringify(null);
              } catch (error) {
                return JSON.stringify({ error: error?.name === 'AbortError'
                  ? 'FTMS email API timeout'
                  : String(error?.message || error || 'FTMS email API error') });
              }
              finally { clearTimeout(timeoutId); }
            })()
            """;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            var json = await ExecuteAsyncJsonStringAsync(script, timeout.Token);
            return DeserializeLatestEmail(json);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"FTMS không phản hồi email của {ticketCode} trong 3 giây.");
        }
    }

    public async Task<StatusHistoryEntry?> GetLatestStatusHistoryAsync(string ticketCode, TicketStatus status, CancellationToken cancellationToken)
    {
        var code = JsonSerializer.Serialize(ticketCode);
        var route = ticketCode.StartsWith("CA", StringComparison.OrdinalIgnoreCase) || ticketCode.StartsWith("AL", StringComparison.OrdinalIgnoreCase)
            ? "case" : "request";
        var expectedStatus = (int)status;
        var script = $$"""
            (async () => {
              try {
                // The ticket page loads its timeline asynchronously from this API.
                // The HTML returned by /edit/{code} does not contain the rendered entries.
                const timelineResponse = await fetch('/ihub/{{route}}/GetTimeLineByCode?code=' + encodeURIComponent({{code}}), {
                  credentials: 'same-origin',
                  headers: { 'X-Requested-With': 'XMLHttpRequest' }
                });
                if (timelineResponse.ok) {
                  const unwrap = (value, depth = 0) => {
                    if (depth > 6 || value == null) return [];
                    if (Array.isArray(value)) return value;
                    if (typeof value === 'string') {
                      try { return unwrap(JSON.parse(value), depth + 1); } catch { return []; }
                    }
                    if (typeof value !== 'object') return [];
                    for (const key of ['data','Data','result','Result','rows','Rows']) {
                      const rows = unwrap(value[key], depth + 1);
                      if (rows.length) return rows;
                    }
                    return [];
                  };
                  const parseDate = value => {
                    if (!value) return null;
                    const raw = String(value).trim();
                    const dotNet = raw.match(/^\/Date\((\d+)(?:[+-]\d+)?\)\/$/);
                    if (dotNet) return new Date(Number(dotNet[1])).toISOString();
                    const parseDateParts = (p1, p2, year, hour, minute, second) => {
                      const num1 = Number(p1);
                      const num2 = Number(p2);
                      if (!num1 || !num2 || num1 > 31 || num2 > 31) return null;
                      let day, month;
                      if (num2 > 12) { month = num1; day = num2; }
                      else if (num1 > 12) { day = num1; month = num2; }
                      else { day = num1; month = num2; }
                      if (month < 1 || month > 12 || day < 1 || day > 31) return null;
                      return `${year}-${String(month).padStart(2,'0')}-${String(day).padStart(2,'0')}T${String(hour||'00').padStart(2,'0')}:${String(minute||'00').padStart(2,'0')}:${String(second||'00').padStart(2,'0')}+07:00`;
                    };
                    const dFirst = raw.match(/^(\d{1,2})\/(\d{1,2})\/(\d{4})(?:\s+(\d{1,2}):(\d{2})(?::(\d{2}))?)?$/);
                    if (dFirst) {
                      const parsed = parseDateParts(dFirst[1], dFirst[2], dFirst[3], dFirst[4], dFirst[5], dFirst[6]);
                      if (parsed) return parsed;
                    }
                    const tFirst = raw.match(/^(\d{1,2}):(\d{2})(?::(\d{2}))?\s*-?\s*(\d{1,2})\/(\d{1,2})\/(\d{4})$/);
                    if (tFirst) {
                      const parsed = parseDateParts(tFirst[4], tFirst[5], tFirst[6], tFirst[1], tFirst[2], tFirst[3]);
                      if (parsed) return parsed;
                    }
                    const local = /^\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}(?::\d{2}(?:\.\d+)?)?$/.test(raw);
                    const parsed = new Date(local ? raw.replace(' ', 'T') + '+07:00' : raw);
                    return Number.isNaN(parsed.getTime()) ? null : parsed.toISOString();
                  };
                  const rows = unwrap(await timelineResponse.json())
                    .map(row => ({ status: Number(row.status ?? row.Status ?? row.statusId ?? row.StatusId),
                      occurredAt: parseDate(row.createDate ?? row.CreateDate ?? row.date ?? row.Date),
                      // The FTMS timeline labels "Thực hiện" with the assigned staff.
                      // "creator" can be the mail service when an email reopens a ticket.
                      actor: row.staffName ?? row.StaffName ?? row.agentName ?? row.AgentName ??
                        row.creator ?? row.Creator ?? null,
                      note: row.note ?? row.Note ?? row.comment ?? row.Comment ?? row.content ?? row.Content ??
                        row.description ?? row.Description ?? row.statusChangeNote ?? row.StatusChangeNote ??
                        row.reason ?? row.Reason ?? null,
                      id: Number(row.id ?? row.Id ?? 0) }))
                    .filter(row => row.occurredAt && Number.isFinite(row.status))
                    .sort((a, b) => new Date(a.occurredAt) - new Date(b.occurredAt) || a.id - b.id);
                  const changes = rows.filter((row, index) => row.status === {{expectedStatus}} &&
                    (index === 0 || rows[index - 1].status !== row.status));
                  if (changes.length) {
                    const latest = changes[changes.length - 1];
                    return JSON.stringify({ status: latest.status, occurredAt: latest.occurredAt, actor: latest.actor, note: latest.note });
                  }
                  if (rows.length) {
                    const latest = rows[rows.length - 1];
                    return JSON.stringify({ status: latest.status, occurredAt: latest.occurredAt, actor: latest.actor, note: latest.note });
                  }
                }
                const editResponse = await fetch('/ihub/{{route}}/edit/' + encodeURIComponent({{code}}), {
                  credentials: 'same-origin'
                });
                if (!editResponse.ok) return JSON.stringify(null);
                const doc = new DOMParser().parseFromString(await editResponse.text(), 'text/html');
                const normalize = value => (value || '').replace(/\s+/g, ' ').trim();
                const statusMap = { 'mới': 0, 'tạo mới': 0, 'phân công': 1, 'đang thực hiện': 2,
                  'hoàn thành': 3, 'tạm ngưng': 4, 'đóng': 5, 'đã đóng': 5, 'hủy': 7, 'đã hủy': 7,
                  'không xử lý': 8 };
                const entries = Array.from(doc.querySelectorAll('li h6')).map(heading => {
                  const item = heading.parentElement;
                  const paragraphs = Array.from(item?.querySelectorAll('p') || []).map(p => normalize(p.textContent));
                  const dateText = paragraphs.find(x => x.startsWith('Ngày:'))?.replace(/^Ngày:\s*/, '') || '';
                  const actor = paragraphs.find(x => x.startsWith('Thực hiện:'))?.replace(/^Thực hiện:\s*/, '') || null;
                  const note = paragraphs.find(x => x.startsWith('Ghi chú:'))?.replace(/^Ghi chú:\s*/, '') || null;
                  const occurredAt = parseDate(dateText);
                  const statusText = normalize(heading.textContent);
                  return { status: statusMap[statusText.toLocaleLowerCase('vi-VN')], occurredAt, actor, note };
                }).filter(x => x.occurredAt && x.status !== null && x.status !== undefined);
                entries.sort((a, b) => new Date(b.occurredAt).getTime() - new Date(a.occurredAt).getTime());
                const matching = entries.find(x => x.status === {{expectedStatus}});
                return JSON.stringify(matching || entries[0] || null);
              } catch { return JSON.stringify(null); }
            })()
            """;
        var json = await ExecuteAsyncJsonStringAsync(script, cancellationToken);
        if (string.IsNullOrWhiteSpace(json) || json == "null") return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.String)
            {
                using var nested = JsonDocument.Parse(root.GetString() ?? "null");
                root = nested.RootElement.Clone();
            }
            if (root.ValueKind != JsonValueKind.Object) return null;
            var actor = root.TryGetProperty("actor", out var actorValue) ? actorValue.GetString() : null;
            var note = root.TryGetProperty("note", out var noteValue) ? noteValue.GetString() : null;
            var occurredText = root.TryGetProperty("occurredAt", out var occurredValue) ? occurredValue.GetString() : null;
            DateTimeOffset? occurredAt = DateTimeOffset.TryParse(occurredText, out var parsed) ? parsed : null;
            var actualStatus = root.TryGetProperty("status", out var statusValue) && statusValue.TryGetInt32(out var parsedStatus)
                ? (TicketStatus)parsedStatus
                : status;
            return new StatusHistoryEntry(actualStatus, occurredAt, actor, note);
        }
        catch (JsonException) { return null; }
    }

    public async Task<MissingTicketProbe?> ProbeMissingTicketAsync(string ticketCode, CancellationToken cancellationToken)
    {
        var normalizedCode = ticketCode?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(normalizedCode))
            return new MissingTicketProbe(false);

        var code = JsonSerializer.Serialize(normalizedCode);
        var script = $$"""
            (async () => {
              const code = {{code}};
              const isCase = /^(CA|AL)/i.test(code);
              const numberOf = value => {
                const parsed = Number(value);
                return value === null || value === undefined || value === '' || !Number.isFinite(parsed) ? null : parsed;
              };
              const statusMap = { 'mới': 0, 'tạo mới': 0, 'new': 0, 'phân công': 1, 'assigned': 1,
                'đang thực hiện': 2, 'đang xử lý': 2, 'in progress': 2, 'hoàn thành': 3, 'completed': 3,
                'tạm ngưng': 4, 'paused': 4, 'đóng': 5, 'đã đóng': 5, 'closed': 5,
                'hủy': 7, 'đã hủy': 7, 'cancelled': 7, 'không xử lý': 8 };
              const statusOf = row => {
                const numeric = numberOf(row?.status ?? row?.Status ?? row?.statusId ?? row?.StatusId);
                if (numeric !== null) return numeric;
                const name = String(row?.statusName ?? row?.StatusName ?? row?.statusText ?? row?.StatusText ?? '')
                  .trim().toLocaleLowerCase('vi-VN');
                return statusMap[name] ?? null;
              };
              const parseDate = value => {
                if (!value) return null;
                const parsed = new Date(value);
                return Number.isNaN(parsed.getTime()) ? null : parsed.toISOString();
              };
              try {
                if (!isCase) {
                  const response = await fetch('/ihub/request/GetMutipleDetail?code=' + encodeURIComponent(code), {
                    credentials: 'same-origin', cache: 'no-store',
                    headers: { 'X-Requested-With': 'XMLHttpRequest' }
                  });
                  if (/\/id\/login|\/adfs\//i.test(new URL(response.url).pathname))
                    return JSON.stringify(null);
                  if (response.status === 404)
                    return JSON.stringify({ exists: false });
                  if (!response.ok)
                    return JSON.stringify(null);
                  const payload = await response.json();
                  if (!payload || typeof payload !== 'object' || !('request' in payload))
                    return JSON.stringify(null);
                  if (payload.request === null)
                    return JSON.stringify({ exists: false });
                  const req = payload.request;
                  return JSON.stringify({
                    exists: true,
                    status: statusOf(req),
                    departmentName: req.departmentName || req.DepartmentName || req.department || req.Department || null,
                    updatedAt: parseDate(req.updateDate || req.UpdateDate || req.createDate || req.CreateDate)
                  });
                }

                const body = new URLSearchParams({ take: '20', skip: '0', page: '1', pageSize: '20',
                  search: code, isMyTicket: '', isAkabot: '', strStatus: '', strRegionID: '', linkDeptId: '',
                  alarmType: '0', isSortByDate: '' });
                const response = await fetch('/ihub/case/GetListCasesV12', {
                  method: 'POST', credentials: 'same-origin', cache: 'no-store',
                  headers: { 'Content-Type': 'application/x-www-form-urlencoded; charset=UTF-8',
                    'X-Requested-With': 'XMLHttpRequest' },
                  body: body.toString()
                });
                if (/\/id\/login|\/adfs\//i.test(new URL(response.url).pathname) || !response.ok)
                  return JSON.stringify(null);
                const payload = await response.json();
                const rows = Array.isArray(payload) ? payload : (payload?.data ?? payload?.Data ?? payload?.rows ?? payload?.Rows);
                if (!Array.isArray(rows)) return JSON.stringify(null);
                const row = rows.find(x => String(x?.code ?? x?.Code ?? x?.caseCode ?? x?.CaseCode ?? '').trim().toLocaleUpperCase('vi-VN') === code.toLocaleUpperCase('vi-VN'));
                if (!row) return JSON.stringify({ exists: false });
                return JSON.stringify({
                  exists: true,
                  status: statusOf(row),
                  departmentName: row.departmentName || row.DepartmentName || row.department || row.Department || null,
                  updatedAt: parseDate(row.updateDate || row.UpdateDate || row.createDate || row.CreateDate)
                });
              } catch {
                return JSON.stringify(null);
              }
            })()
            """;
        try
        {
            var json = await ExecuteAsyncJsonStringAsync(script, cancellationToken);
            if (string.IsNullOrWhiteSpace(json) || json == "null") return null;
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.String)
            {
                using var nested = JsonDocument.Parse(root.GetString() ?? "null");
                root = nested.RootElement.Clone();
            }
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("exists", out var existsValue) ||
                (existsValue.ValueKind != JsonValueKind.True && existsValue.ValueKind != JsonValueKind.False))
                return null;
            var exists = existsValue.GetBoolean();
            TicketStatus? status = root.TryGetProperty("status", out var statusValue) &&
                statusValue.TryGetInt32(out var statusInt) && Enum.IsDefined(typeof(TicketStatus), statusInt)
                ? (TicketStatus)statusInt
                : null;
            var departmentName = root.TryGetProperty("departmentName", out var deptValue) && deptValue.ValueKind == JsonValueKind.String
                ? deptValue.GetString()
                : null;
            DateTimeOffset? updatedAt = root.TryGetProperty("updatedAt", out var updValue) && updValue.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(updValue.GetString(), out var parsedUpd)
                ? parsedUpd
                : null;
            return new MissingTicketProbe(exists, status, departmentName, updatedAt);
        }
        catch { return null; }
    }

    public Task BeginLoginRecoveryAsync(CancellationToken cancellationToken)
    {
        InvalidateCurrentUser();
        return _loginRecovery.BeginAsync(cancellationToken);
    }

    public void NotifyTargetReached()
    {
        InvalidateCurrentUser();
        _loginRecovery.NotifyTargetReached();
    }

    public bool IsTargetUri(Uri uri) => _loginRecovery.IsTargetUri(uri);

    internal Task<bool> IsLoginDocumentAsync(CancellationToken cancellationToken) =>
        _loginRecovery.IsLoginDocumentAsync(cancellationToken);

    private void InvalidateCurrentUser()
    {
        _identityGeneration++;
        _currentUser = null;
    }

    private static bool IsAuthenticationError(string message) =>
        message.Contains("401", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("403", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("đăng nhập", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("login", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("authentication", StringComparison.OrdinalIgnoreCase);

    private static CurrentUserIdentity? DeserializeCurrentUser(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || json == "null") return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.String)
            {
                using var nested = JsonDocument.Parse(root.GetString() ?? "null");
                root = nested.RootElement.Clone();
            }
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("userId", out var userIdValue)) return null;
            var userId = userIdValue.ValueKind == JsonValueKind.Number ? userIdValue.GetInt64() :
                long.TryParse(userIdValue.ToString(), out var parsedUserId) ? parsedUserId : 0;
            if (userId <= 0) return null;
            string? ReadString(string name) => root.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null
                ? string.IsNullOrWhiteSpace(value.ToString()) ? null : value.ToString().Trim() : null;
            long? ReadLong(string name) => root.TryGetProperty(name, out var value) && long.TryParse(value.ToString(), out var parsed)
                ? parsed : null;
            return new CurrentUserIdentity(userId, ReadString("userName"), ReadLong("departmentId"), ReadString("departmentName"));
        }
        catch (JsonException) { return null; }
    }

    private const string CurrentUserScript = """
        (() => {
          try {
            const text = value => value == null || String(value).trim() === '' ? null : String(value).trim();
            let userId = Number(globalThis.userID);
            let userName = globalThis.Username;
            let deptId = Number(globalThis.UserDept);
            let deptName = globalThis.DepartmentName;

            if (Number.isInteger(userId) && userId > 0) {
              return JSON.stringify({
                userId,
                userName: text(userName),
                departmentId: Number.isFinite(deptId) ? deptId : null,
                departmentName: text(deptName)
              });
            }

            for (const script of document.querySelectorAll('script')) {
              const content = script.textContent || '';
              if (content.includes('userID') && content.includes('Username')) {
                const uidM = content.match(/(?:var\s+|window\.)?userID\s*=\s*['"]?(\d+)['"]?/i);
                const unameM = content.match(/(?:var\s+|window\.)?Username\s*=\s*['"]([^'"]+)['"]/i);
                const udeptM = content.match(/(?:var\s+|window\.)?UserDept\s*=\s*['"]?(\d+)['"]?/i);
                const dnameM = content.match(/(?:var\s+|window\.)?DepartmentName\s*=\s*['"]([^'"]+)['"]/i);
                if (uidM && uidM[1]) {
                  userId = Number(uidM[1]);
                  userName = unameM ? unameM[1] : null;
                  deptId = udeptM ? Number(udeptM[1]) : null;
                  deptName = dnameM ? dnameM[1] : null;
                  if (Number.isInteger(userId) && userId > 0) {
                    return JSON.stringify({
                      userId,
                      userName: text(userName),
                      departmentId: Number.isFinite(deptId) ? deptId : null,
                      departmentName: text(deptName)
                    });
                  }
                }
              }
            }

            return JSON.stringify(null);
          } catch { return JSON.stringify(null); }
        })()
        """;

    private const string CurrentUserAsyncScript = """
        (async () => {
          try {
            const text = value => value == null || String(value).trim() === '' ? null : String(value).trim();
            let userId = Number(globalThis.userID);
            let userName = globalThis.Username;
            let deptId = Number(globalThis.UserDept);
            let deptName = globalThis.DepartmentName;

            if (Number.isInteger(userId) && userId > 0) {
              return JSON.stringify({
                userId,
                userName: text(userName),
                departmentId: Number.isFinite(deptId) ? deptId : null,
                departmentName: text(deptName)
              });
            }

            try {
              const resp = await fetch('/ihub/list?tab=2', { credentials: 'same-origin', cache: 'no-store' });
              if (resp.ok) {
                const html = await resp.text();
                const uidM = html.match(/(?:var\s+|window\.)?userID\s*=\s*['"]?(\d+)['"]?/i);
                const unameM = html.match(/(?:var\s+|window\.)?Username\s*=\s*['"]([^'"]+)['"]/i);
                const udeptM = html.match(/(?:var\s+|window\.)?UserDept\s*=\s*['"]?(\d+)['"]?/i);
                const dnameM = html.match(/(?:var\s+|window\.)?DepartmentName\s*=\s*['"]([^'"]+)['"]/i);
                if (uidM && uidM[1]) {
                  userId = Number(uidM[1]);
                  userName = unameM ? unameM[1] : null;
                  deptId = udeptM ? Number(udeptM[1]) : null;
                  deptName = dnameM ? dnameM[1] : null;
                  if (Number.isInteger(userId) && userId > 0) {
                    return JSON.stringify({
                      userId,
                      userName: text(userName),
                      departmentId: Number.isFinite(deptId) ? deptId : null,
                      departmentName: text(deptName)
                    });
                  }
                }
              }
            } catch {}

            return JSON.stringify(null);
          } catch {
            return JSON.stringify(null);
          }
        })()
        """;

    private async Task<string> ExecuteJsonStringAsync(string script)
    {
        var operation = await webView.Dispatcher.InvokeAsync(() => webView.ExecuteScriptAsync(script));
        var raw = await operation;
        try { return JsonSerializer.Deserialize<string>(raw) ?? "null"; }
        catch (JsonException) { return raw; }
    }

    private async Task<string> ExecuteAsyncJsonStringAsync(string script, CancellationToken cancellationToken)
    {
        var requestId = Guid.NewGuid().ToString("N");
        var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<CoreWebView2WebMessageReceivedEventArgs> handler = (_, args) =>
        {
            try
            {
                using var payload = JsonDocument.Parse(args.WebMessageAsJson);
                var root = payload.RootElement;
                if (root.ValueKind != JsonValueKind.Object ||
                    !root.TryGetProperty("type", out var type) || type.GetString() != "ftms-async-result" ||
                    !root.TryGetProperty("id", out var id) || id.GetString() != requestId) return;
                if (root.TryGetProperty("error", out var error))
                    completion.TrySetException(new InvalidOperationException(error.ToString()));
                else if (root.TryGetProperty("value", out var value))
                    completion.TrySetResult(value.ValueKind == JsonValueKind.String ? value.GetString() ?? "null" : value.GetRawText());
            }
            catch (JsonException) { }
        };
        var code = $$"""
            (() => {
              Promise.resolve({{script}}).then(
                value => chrome.webview.postMessage({ type: 'ftms-async-result', id: '{{requestId}}', value }),
                error => chrome.webview.postMessage({ type: 'ftms-async-result', id: '{{requestId}}', error: String(error) })
              );
            })()
            """;
        await webView.Dispatcher.InvokeAsync(() => webView.CoreWebView2.WebMessageReceived += handler);
        try
        {
            var operation = await webView.Dispatcher.InvokeAsync(() => webView.ExecuteScriptAsync(code));
            await operation.WaitAsync(cancellationToken);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            try { return await completion.Task.WaitAsync(timeout.Token); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("FTMS API không phản hồi trong 30 giây.");
            }
        }
        finally
        {
            await webView.Dispatcher.InvokeAsync(() => webView.CoreWebView2.WebMessageReceived -= handler);
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private static LatestEmail? DeserializeLatestEmail(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || json == "null") return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.String) return DeserializeLatestEmail(root.GetString() ?? "null");
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (root.TryGetProperty("error", out var error))
                throw new InvalidOperationException(error.GetString() ?? "Không thể đọc email FTMS.");
            string? ReadString(string name) => root.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null
                ? value.ToString() : null;
            var sentAtText = ReadString("sentAt");
            DateTimeOffset? sentAt = DateTimeOffset.TryParse(sentAtText, out var parsed) ? parsed : null;
            return new LatestEmail(ReadString("id"), sentAt, ReadString("from"), ReadString("subject"), ReadString("body"));
        }
        catch (JsonException) { return null; }
    }

    private static IReadOnlyList<TicketSnapshot> DeserializeTickets(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new InvalidOperationException("FTMS API không trả về dữ liệu.");

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.String)
                return DeserializeTickets(root.GetString() ?? string.Empty);
            if (root.ValueKind == JsonValueKind.Array)
                return DeserializeTicketsList(root);
            if (root.ValueKind == JsonValueKind.Object &&
                (root.TryGetProperty("data", out var data) || root.TryGetProperty("Data", out data)) &&
                data.ValueKind == JsonValueKind.Array)
            {
                return DeserializeTicketsList(data);
            }
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("FTMS API trả về JSON không hợp lệ.", ex);
        }

        throw new InvalidOperationException("FTMS API không trả về danh sách dữ liệu.");
    }

    private static List<TicketSnapshot> DeserializeTicketsList(JsonElement arrayElement)
    {
        var list = new List<TicketSnapshot>();
        foreach (var element in arrayElement.EnumerateArray())
        {
            try
            {
                var ticket = JsonSerializer.Deserialize<TicketSnapshot>(element.GetRawText(), JsonOptions);
                if (ticket is not null && !string.IsNullOrWhiteSpace(ticket.Code))
                    list.Add(ticket);
            }
            catch (JsonException)
            {
                var fallback = TryDeserializeTicketResilient(element);
                if (fallback is not null && !string.IsNullOrWhiteSpace(fallback.Code))
                    list.Add(fallback);
            }
        }
        return list;
    }

    private static TicketSnapshot? TryDeserializeTicketResilient(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Object) return null;
        string? GetStr(string name) => el.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
        long? GetLong(string name) => el.TryGetProperty(name, out var p) && p.TryGetInt64(out var v) ? v : null;
        int? GetInt(string name) => el.TryGetProperty(name, out var p) && p.TryGetInt32(out var v) ? v : null;
        DateTimeOffset? GetDate(string name)
        {
            var s = GetStr(name);
            return DateTimeOffset.TryParse(s, out var d) ? d : null;
        }

        var code = GetStr("code") ?? GetStr("Code");
        if (string.IsNullOrWhiteSpace(code)) return null;

        var statusInt = GetInt("status") ?? GetInt("Status") ?? 0;
        var status = Enum.IsDefined(typeof(TicketStatus), statusInt) ? (TicketStatus)statusInt : TicketStatus.New;

        return new TicketSnapshot
        {
            Code = code.Trim(),
            Status = status,
            Title = GetStr("title") ?? GetStr("Title"),
            CreatedAt = GetDate("createdAt") ?? GetDate("CreatedAt"),
            UpdatedAt = GetDate("updatedAt") ?? GetDate("UpdatedAt"),
            UpdatedBy = GetStr("updatedBy") ?? GetStr("UpdatedBy"),
            ClosedAt = GetDate("closedAt") ?? GetDate("ClosedAt"),
            ClosedByUserId = GetLong("closedByUserId") ?? GetLong("ClosedByUserId"),
            ClosedByName = GetStr("closedByName") ?? GetStr("ClosedByName"),
            AssigneeId = GetLong("assigneeId") ?? GetLong("AssigneeId"),
            AssigneeName = GetStr("assigneeName") ?? GetStr("AssigneeName"),
            DepartmentId = GetLong("departmentId") ?? GetLong("DepartmentId"),
            DepartmentName = GetStr("departmentName") ?? GetStr("DepartmentName"),
            SlaDeviationMinutes = GetInt("slaDeviationMinutes") ?? GetInt("SlaDeviationMinutes"),
            SlaType = GetInt("slaType") ?? GetInt("SlaType"),
            SlaTimeMinutes = GetInt("slaTimeMinutes") ?? GetInt("SlaTimeMinutes"),
            LastResponseMinutes = GetInt("lastResponseMinutes") ?? GetInt("LastResponseMinutes"),
            ContractNumber = GetStr("contractNumber") ?? GetStr("ContractNumber"),
            RequestCatalogName = GetStr("requestCatalogName") ?? GetStr("RequestCatalogName"),
            RequestDetailCatalogName = GetStr("requestDetailCatalogName") ?? GetStr("RequestDetailCatalogName"),
            CustomerName = GetStr("customerName") ?? GetStr("CustomerName"),
            Source = GetInt("source") ?? GetInt("Source"),
            RequestLevel = GetInt("requestLevel") ?? GetInt("RequestLevel"),
            HasComplianceMetadata = el.TryGetProperty("hasComplianceMetadata", out var hcm) && hcm.ValueKind == JsonValueKind.True
        };
    }
}
