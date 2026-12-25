import type { AxiosInstance, AxiosRequestConfig } from 'axios'
import type { QuietRequestConfig } from '../../api/client'
import type * as Api from '../../api/generated/api-types'
import type {
  AccountCreate, ActiveStatus, ApiResponses, ApiRoute, ApprovalStatus, ApproverOption, AuditRow, Company,
  CompanyListItem, CompanyOption, CompanyOrderItem, CompanyUpsert, DepartmentNode, DownloadSession, FlowNodeInput, FlowTemplate,
  FlowTemplateCreate, FlowTemplateDefinitionUpdate, FlowTemplateUpdate, InternalUserOption, Page, PendingTask,
  RetentionTemplate, RetentionTemplateCreate, RetentionTemplateUpdate, RoutingPreview, SendableItem, SettingItem, SettingUpdateItem,
  TransferCreate, TransferDetail, TransferSummary, TransferUpdate, UploadedFile, UploadInit, UploadInitRequest,
  CompanyContact, CompanyContactUpsert, InternalRecipient, RecipientChoice, VendorAccount,
} from './types'

export interface TransferQuery {
  page?: number
  pageSize?: number
  direction?: string
  status?: string
  approvalStatus?: ApprovalStatus
  keyword?: string
  companyId?: number
  mine?: boolean
  toMe?: boolean
  /** latest（默认）：仍有文件在服务器上；purged：全部文件已从服务器删除的历史记录。 */
  scope?: 'latest' | 'purged'
  sender?: string
  /** 内部发送人当前所属组织，包含下级；仅内部入口使用。 */
  departmentId?: number
  /** 提交时间范围：起（含）止（不含），ISO 时刻。 */
  sentFrom?: string
  sentTo?: string
}

type RouteOf<M extends string> = Extract<ApiRoute, `${M} ${string}`>

/**
 * The generated response with every member also allowed to be null. A UI type `T` bound to
 * route `K` must satisfy `T extends Relaxed<ApiResponses[K]>`: it may narrow string fields to
 * literal unions and restore nullability the OpenAPI document drops (nullable `$ref`s), but a
 * missing/renamed field or a changed primitive type fails to compile.
 */
type Relaxed<T> = T extends readonly (infer E)[]
  ? readonly (Relaxed<E> | null)[]
  : T extends object ? { [P in keyof T]: Relaxed<T[P]> | null } : T

/**
 * Typed gateway to /api/v1/oem. The same class serves internal staff (shared
 * collaboration HTTP client, internal session) and OEM accounts (portal HTTP
 * client, OEM session); the server decides what each realm may do.
 *
 * Each helper names the route key of the generated `ApiResponses` map and the UI type
 * returned for it; the UI type is checked against the generated response.
 */
export class OemApi {
  readonly http: AxiosInstance

  constructor(http: AxiosInstance) {
    this.http = http
  }

  private async get<K extends RouteOf<'GET'>, T extends Relaxed<ApiResponses[K]>>(url: string, params?: object, config?: AxiosRequestConfig): Promise<T> {
    return (await this.http.get<T>(url, { ...config, params })).data
  }

  private async post<K extends RouteOf<'POST'>, T extends Relaxed<ApiResponses[K]>>(url: string, body?: object, config?: AxiosRequestConfig): Promise<T> {
    const response = config ? await this.http.post<T>(url, body ?? {}, config) : await this.http.post<T>(url, body ?? {})
    return response.data
  }

  private async put<K extends RouteOf<'PUT'>, T extends Relaxed<ApiResponses[K]>>(url: string, body?: object): Promise<T> {
    return (await this.http.put<T>(url, body ?? {})).data
  }

  private async delete<K extends RouteOf<'DELETE'>>(url: string, params?: object): Promise<void> {
    if (params) await this.http.delete<ApiResponses[K]>(url, { params })
    else await this.http.delete<ApiResponses[K]>(url)
  }

  // Outsourcing list of the vendor's own company (portal only)
  outsourceItems = (query: { page: number; pageSize: number; keyword?: string; includeClosed?: boolean }) =>
    this.get<'GET /oem/outsource-items', ApiResponses['GET /oem/outsource-items']>('/oem/outsource-items',
      { ...query, keyword: query.keyword || undefined, includeClosed: query.includeClosed ? 'true' : undefined })
  itemFiles = (id: number) => this.get<'GET /oem/outsource-items/{id}/files', Api.OutsourceItemFilesResponse>(`/oem/outsource-items/${id}/files`)
  itemFunctionSpec = (id: number) =>
    this.get<'GET /oem/outsource-items/{id}/function-spec', Api.OutsourceFunctionSpecResponse>(`/oem/outsource-items/${id}/function-spec`)
  itemFunctionSpecBlob = (id: number, fileId: number, signal?: AbortSignal, onProgress?: (loaded: number) => void) =>
    this.http.get<ApiResponses['GET /oem/outsource-items/{id}/function-spec/files/{fileId}/content']>(
      `/oem/outsource-items/${id}/function-spec/files/${fileId}/content`, {
        responseType: 'blob', timeout: 0, signal,
        ...(onProgress ? { onDownloadProgress: (event) => onProgress(event.loaded) } : {}),
      })
  specArchive = (realm: 'internal' | 'oem', id: number, fileId: number, signal: AbortSignal) => {
    const options = { timeout: 0, signal }
    return realm === 'internal'
      ? this.http.get<ApiResponses['GET /outsource/items/{id}/function-spec/files/{fileId}/archive']>(
        `/outsource/items/${id}/function-spec/files/${fileId}/archive`, options)
      : this.http.get<ApiResponses['GET /oem/outsource-items/{id}/function-spec/files/{fileId}/archive']>(
        `/oem/outsource-items/${id}/function-spec/files/${fileId}/archive`, options)
  }
  specArchiveBlob = (realm: 'internal' | 'oem', id: number, fileId: number, entryId: number,
    version: string, signal: AbortSignal, onProgress?: (loaded: number) => void) => {
    const options: AxiosRequestConfig = {
      responseType: 'blob', timeout: 0, params: { version }, signal,
      onDownloadProgress: onProgress && (event => onProgress(event.loaded)),
    }
    return realm === 'internal'
      ? this.http.get<ApiResponses['GET /outsource/items/{id}/function-spec/files/{fileId}/archive/{entryId}/content']>(
        `/outsource/items/${id}/function-spec/files/${fileId}/archive/${entryId}/content`, options)
      : this.http.get<ApiResponses['GET /oem/outsource-items/{id}/function-spec/files/{fileId}/archive/{entryId}/content']>(
        `/oem/outsource-items/${id}/function-spec/files/${fileId}/archive/${entryId}/content`, options)
  }
  downloadSpec = (realm: 'internal' | 'oem', id: number, fileId: number, entry?: { id: number; version: string }) => {
    const options: AxiosRequestConfig = { responseType: 'blob', timeout: 0, params: entry && { version: entry.version } }
    if (entry) return realm === 'internal'
      ? this.http.get<ApiResponses['GET /outsource/items/{id}/function-spec/files/{fileId}/archive/{entryId}/download']>(
        `/outsource/items/${id}/function-spec/files/${fileId}/archive/${entry.id}/download`, options)
      : this.http.get<ApiResponses['GET /oem/outsource-items/{id}/function-spec/files/{fileId}/archive/{entryId}/download']>(
        `/oem/outsource-items/${id}/function-spec/files/${fileId}/archive/${entry.id}/download`, options)
    return realm === 'internal'
      ? this.http.get<ApiResponses['GET /outsource/items/{id}/function-spec/files/{fileId}/download']>(
        `/outsource/items/${id}/function-spec/files/${fileId}/download`, options)
      : this.http.get<ApiResponses['GET /oem/outsource-items/{id}/function-spec/files/{fileId}/download']>(
        `/oem/outsource-items/${id}/function-spec/files/${fileId}/download`, options)
  }
  downloadSpecBatch = (realm: 'internal' | 'oem', id: number, fileIds: number[], signal: AbortSignal) => {
    const options: AxiosRequestConfig = { responseType: 'blob', timeout: 0, signal }
    return realm === 'internal'
      ? this.http.post<ApiResponses['POST /outsource/items/{id}/function-spec/batch-download']>(
        `/outsource/items/${id}/function-spec/batch-download`, { fileIds }, options)
      : this.http.post<ApiResponses['POST /oem/outsource-items/{id}/function-spec/batch-download']>(
        `/oem/outsource-items/${id}/function-spec/batch-download`, { fileIds }, options)
  }
  reportSpecEvent = (id: number, fileId: number, event: { action: 'preview'; result: 'success' | 'failure'; ticket: string }) =>
    this.http.post<ApiResponses['POST /oem/outsource-items/{id}/function-spec/files/{fileId}/events']>(`/oem/outsource-items/${id}/function-spec/files/${fileId}/events`, event)
  setOutsourceElectricalHandoff = (id: number, body: Api.OutsourceElectricalHandoffRequest) =>
    this.post<'POST /oem/outsource-items/{id}/electrical-handoff', Api.OutsourceVendorRow>(`/oem/outsource-items/${id}/electrical-handoff`, body)
  outsourceExport = async (query: { keyword?: string; includeClosed?: boolean }) =>
    (await this.http.get<ApiResponses['GET /oem/outsource-items/export']>('/oem/outsource-items/export', {
      params: { keyword: query.keyword || undefined, includeClosed: query.includeClosed ? 'true' : undefined },
      responseType: 'blob', timeout: 0,
    })).data as Blob

  // Unified read-only contact matrix of the vendor's own company (portal only)
  contactMatrix = () => this.get<'GET /oem/contacts', ApiResponses['GET /oem/contacts']>('/oem/contacts')
  saveContactHeaderNote = (headerNote: string, expectedVersion: number, departmentId?: number) =>
    this.put<'PUT /oem/contacts/header-note', ApiResponses['GET /oem/contacts']>('/oem/contacts/header-note', { headerNote, expectedVersion, departmentId })
  saveContactVendorProject = (rows: { rowId: number; expectedVersion: number }[], vendorProject: string, columnId?: number) =>
    this.put<'PUT /oem/contacts/vendor-projects', ApiResponses['GET /oem/contacts']>('/oem/contacts/vendor-projects', { rows, vendorProject, columnId })
  contactMatrixExport = async () =>
    (await this.http.get<ApiResponses['GET /oem/contacts/export']>('/oem/contacts/export', {
      responseType: 'blob', timeout: 0,
    })).data as Blob

  // Transfers
  sendableItems = (workOrderNo: string, signal?: AbortSignal) =>
    this.get<'GET /oem/sendable-items', SendableItem[]>('/oem/sendable-items', { workOrderNo }, { signal })
  listTransfers = (query: TransferQuery) =>
    this.get<'GET /oem/transfers', Page<TransferSummary>>('/oem/transfers', {
      ...query, mine: query.mine ? 'true' : undefined, toMe: query.toMe ? 'true' : undefined,
    })
  transfer = (id: number) => this.get<'GET /oem/transfers/{id}', TransferDetail>(`/oem/transfers/${id}`)
  createTransfer = (body: TransferCreate) => this.post<'POST /oem/transfers', TransferDetail>('/oem/transfers', body)
  updateTransfer = (id: number, body: TransferUpdate) => this.put<'PUT /oem/transfers/{id}', TransferDetail>(`/oem/transfers/${id}`, body)
  deleteDraft = (id: number, version: number) => this.delete<'DELETE /oem/transfers/{id}'>(`/oem/transfers/${id}`, { version })
  /** A vendor sending files also passes the company staff to notify (chosen from its notification list). */
  send = (id: number, version: number, recipientUserIds?: number[], signerName?: string) =>
    this.post<'POST /oem/transfers/{id}/send', TransferDetail>(`/oem/transfers/${id}/send`,
      (recipientUserIds ? { version, recipientUserIds, signerName: signerName?.trim() || null } : { version }) satisfies Api.TransferSendRequest)
  transferRecipientChoices = () =>
    this.get<'GET /oem/transfer-recipient-choices', RecipientChoice[]>('/oem/transfer-recipient-choices')
  cancel = (id: number, reason: string, version: number) =>
    this.post<'POST /oem/transfers/{id}/cancel', TransferDetail>(`/oem/transfers/${id}/cancel`, { reason, version } satisfies Api.CancelTransferRequest)
  /** The internal sender takes back a transfer that no approver has approved yet. */
  withdraw = (id: number, version: number) =>
    this.post<'POST /oem/transfers/{id}/withdraw', TransferDetail>(`/oem/transfers/${id}/withdraw`, { version } satisfies Api.TransferVersionRequest)
  removeFile = (fileId: number) => this.delete<'DELETE /oem/files/{id}'>(`/oem/files/${fileId}`)

  // Uploads
  /** The extensions this side may upload; checked in the browser so an unsupported file never creates a draft. */
  /** What this side may do when it starts a send (whether the work order can be skipped when the search finds none). */
  sendOptions = () => this.get<'GET /oem/send-options', Api.OemSendOptionsResponse>('/oem/send-options')
  uploadRules = () => this.get<'GET /oem/upload-rules', { allowedExtensions: string[] }>('/oem/upload-rules')
  initUpload = (
    transferId: number, body: UploadInitRequest, signal?: AbortSignal,
    quiet: Pick<QuietRequestConfig, 'quietNetworkError'> = {},
  ) =>
    this.post<'POST /oem/transfers/{id}/uploads/init', UploadInit>(
      `/oem/transfers/${transferId}/uploads/init`,
      body,
      { ...quiet, ...(signal && { signal }) } as QuietRequestConfig,
    )
  /**
   * `sha256` is the chunk's lowercase hex SHA-256, sent as `X-Chunk-SHA256` for the server to verify.
   * `quiet` uses the shared `QuietRequestConfig` flags so automatic retries do not raise global toasts.
   */
  putChunk = async (
    sessionId: string, index: number, blob: Blob, sha256: string, signal?: AbortSignal,
    quiet: Pick<QuietRequestConfig, 'quietNetworkError' | 'quietClientError'> = {},
  ) => {
    await this.http.put<ApiResponses['PUT /oem/uploads/{sessionId}/chunks/{index}']>(`/oem/uploads/${sessionId}/chunks/${index}`, blob, {
      ...quiet,
      headers: { 'Content-Type': 'application/octet-stream', 'X-Chunk-SHA256': sha256 }, signal, timeout: 0,
    } as QuietRequestConfig)
  }
  merge = (sessionId: string, signal?: AbortSignal) =>
    this.post<'POST /oem/uploads/{sessionId}/merge', UploadedFile>(
      `/oem/uploads/${sessionId}/merge`,
      {},
      signal ? { timeout: 0, signal } : { timeout: 0 },
    )
  abortUpload = async (sessionId: string, quiet?: Pick<QuietRequestConfig, 'quietConflict'>) => {
    const config: QuietRequestConfig = { ...quiet }
    if (quiet) await this.http.delete<ApiResponses['DELETE /oem/uploads/{sessionId}']>(`/oem/uploads/${sessionId}`, config)
    else await this.delete<'DELETE /oem/uploads/{sessionId}'>(`/oem/uploads/${sessionId}`)
  }

  // Content
  previewBlob = async (fileId: number, signal?: AbortSignal, onProgress?: (loaded: number) => void) =>
    (await this.http.get<ApiResponses['GET /oem/files/{id}/content']>(`/oem/files/${fileId}/content`, {
      responseType: 'blob',
      timeout: 0,
      signal,
      ...(onProgress ? { onDownloadProgress: (event) => onProgress(event.loaded) } : {}),
    })).data as Blob
  startDownload = (fileId: number, quiet?: Pick<QuietRequestConfig, 'quietNetworkError'>) =>
    this.post<'POST /oem/files/{id}/download-sessions', DownloadSession>(`/oem/files/${fileId}/download-sessions`,
      undefined, quiet as QuietRequestConfig | undefined)

  // Approvals
  pendingApprovals = (params: { page?: number; pageSize?: number } = {}) =>
    this.get<'GET /oem/approvals/pending', Page<PendingTask>>('/oem/approvals/pending', params)
  approve = (taskId: number, version: number, reason?: string) =>
    this.post<'POST /oem/approvals/{taskId}/approve', TransferDetail>(`/oem/approvals/${taskId}/approve`, { version, reason } satisfies Api.ApprovalDecisionRequest)
  reject = (taskId: number, version: number, reason: string) =>
    this.post<'POST /oem/approvals/{taskId}/reject', TransferDetail>(`/oem/approvals/${taskId}/reject`, { version, reason } satisfies Api.ApprovalDecisionRequest)

  // Options for senders
  companyOptions = () => this.get<'GET /oem/company-options', CompanyOption[]>('/oem/company-options')
  retentionOptions = () => this.get<'GET /oem/retention-template-options', RetentionTemplate[]>('/oem/retention-template-options')

  // Administration (internal staff only)
  exportCompanies = (params: { keyword?: string; status?: string }) =>
    this.get<'GET /oem/companies/export', Api.OemCompanyExportRow[]>('/oem/companies/export', params)
  exportAccounts = (params: { keyword?: string; status?: string }) =>
    this.get<'GET /oem/accounts/export', Api.OemAccountExportRow[]>('/oem/accounts/export', params)
  exportContacts = (params: { keyword?: string; status?: string }) =>
    this.get<'GET /oem/company-contacts/export', Api.OemContactExportRow[]>('/oem/company-contacts/export', params)
  companies = (params: { page: number; pageSize: number; keyword?: string; status?: string }) =>
    this.get<'GET /oem/companies', Page<CompanyListItem>>('/oem/companies', params)
  importCompanies = (rows: Api.OemCompanyImportRow[]) =>
    this.post<'POST /oem/companies/import', Api.OemImportResponse>('/oem/companies/import', { rows })
  createCompany = (body: CompanyUpsert) => this.post<'POST /oem/companies', Company>('/oem/companies', body)
  updateCompany = (id: number, body: CompanyUpsert) => this.put<'PUT /oem/companies/{id}', Company>(`/oem/companies/${id}`, body)
  setCompanyStatus = (id: number, status: ActiveStatus) =>
    this.put<'PUT /oem/companies/{id}/status', Company>(`/oem/companies/${id}/status`, { status } satisfies Api.OemStatusRequest)
  setCompanyElectricalHandoff = (id: number, allow: boolean) =>
    this.put<'PUT /oem/companies/{id}/electrical-handoff', Company>(`/oem/companies/${id}/electrical-handoff`, { allow } satisfies Api.OemElectricalHandoffSwitchRequest)
  companyOrder = () => this.get<'GET /oem/companies/order', CompanyOrderItem[]>('/oem/companies/order')
  saveCompanyOrder = (ids: number[]) =>
    this.put<'PUT /oem/companies/order', CompanyOrderItem[]>('/oem/companies/order', { ids } satisfies Api.OemCompanyOrderRequest)
  deleteCompany = (id: number) => this.delete<'DELETE /oem/companies/{id}'>(`/oem/companies/${id}`)
  accounts = (companyId: number) => this.get<'GET /oem/companies/{id}/accounts', VendorAccount[]>(`/oem/companies/${companyId}/accounts`)
  importAccounts = (companyId: number, rows: Api.OemAccountImportRow[]) =>
    this.post<'POST /oem/companies/{id}/accounts/import', Api.OemImportResponse>(`/oem/companies/${companyId}/accounts/import`, { rows })
  createAccount = (companyId: number, body: AccountCreate) =>
    this.post<'POST /oem/companies/{id}/accounts', VendorAccount>(`/oem/companies/${companyId}/accounts`, body)
  updateContact = (id: number, body: Api.OemCompanyContactUpsert) => this.put<'PUT /oem/company-contacts/{id}', CompanyContact>(`/oem/company-contacts/${id}`, body)
  deleteContact = async (id: number, expectedEmail: string) => {
    await this.http.delete<ApiResponses['DELETE /oem/company-contacts/{id}']>(`/oem/company-contacts/${id}`, {
      data: { expectedEmail },
    })
  }
  setContactStatus = (id: number, status: 'ACTIVE' | 'DISABLED') => this.put<'PUT /oem/company-contacts/{id}/status', CompanyContact>(`/oem/company-contacts/${id}/status`, { status })
  contacts = (companyId: number) => this.get<'GET /oem/companies/{id}/contacts', CompanyContact[]>(`/oem/companies/${companyId}/contacts`)
  importContacts = (companyId: number, rows: Api.OemCompanyContactImportRow[]) =>
    this.post<'POST /oem/companies/{id}/contacts/import', Api.OemImportResponse>(`/oem/companies/${companyId}/contacts/import`, { rows })
  /** The one notification list (the same for every vendor): everyone with view + download by default, removed ones marked. */
  allInternalRecipients = () =>
    this.get<'GET /oem/internal-recipients', InternalRecipient[]>('/oem/internal-recipients')
  /** Puts the chosen people back on the notification list (re-import). */
  restoreRecipients = (userIds: number[]) =>
    this.post<'POST /oem/internal-recipients/restore', InternalRecipient[]>('/oem/internal-recipients/restore', { userIds } satisfies Api.OemRecipientRestoreRequest)
  /** Removes a person from (or restores them to) the notification list. */
  setRecipientRemovedFromAll = (userId: number, removed: boolean) =>
    this.put<'PUT /oem/internal-recipients/{userId}', InternalRecipient[]>(
      `/oem/internal-recipients/${userId}`, { removed } satisfies Api.OemRecipientRemovalRequest)
  createContact = (companyId: number, body: CompanyContactUpsert) =>
    this.post<'POST /oem/companies/{id}/contacts', CompanyContact>(`/oem/companies/${companyId}/contacts`, body)
  setAccountStatus = (id: number, status: ActiveStatus) =>
    this.put<'PUT /oem/accounts/{id}/status', VendorAccount>(`/oem/accounts/${id}/status`, { status } satisfies Api.OemStatusRequest)
  deleteAccount = (id: number) => this.delete<'DELETE /oem/accounts/{id}'>(`/oem/accounts/${id}`)
  resetAccountPassword = async (id: number, newPassword: string) => {
    await this.put<'PUT /oem/accounts/{id}/password', ApiResponses['PUT /oem/accounts/{id}/password']>(
      `/oem/accounts/${id}/password`, { newPassword } satisfies Api.OemPasswordReset)
  }

  retentionTemplates = () => this.get<'GET /oem/retention-templates', RetentionTemplate[]>('/oem/retention-templates')
  retentionImpact = (body: RetentionTemplateCreate) =>
    this.post<'POST /oem/retention-templates/impact', Api.OemRetentionImpactResponse>('/oem/retention-templates/impact', body)
  createRetention = (body: RetentionTemplateCreate) =>
    this.post<'POST /oem/retention-templates', RetentionTemplate>('/oem/retention-templates', body)
  updateRetention = (id: number, body: RetentionTemplateUpdate) =>
    this.put<'PUT /oem/retention-templates/{id}', RetentionTemplate>(`/oem/retention-templates/${id}`, body)

  flowTemplates = () => this.get<'GET /oem/flow-templates', FlowTemplate[]>('/oem/flow-templates')
  createFlowTemplate = (body: FlowTemplateCreate) => this.post<'POST /oem/flow-templates', FlowTemplate>('/oem/flow-templates', body)
  updateFlowTemplate = (id: number, body: FlowTemplateUpdate) =>
    this.put<'PUT /oem/flow-templates/{id}', FlowTemplate>(`/oem/flow-templates/${id}`, body)
  updateFlowTemplateDefinition = (id: number, body: FlowTemplateDefinitionUpdate) =>
    this.put<'PUT /oem/flow-templates/{id}/definition', FlowTemplate>(`/oem/flow-templates/${id}/definition`, body)
  replaceFlowNodes = (id: number, nodes: FlowNodeInput[], version: number) =>
    this.put<'PUT /oem/flow-templates/{id}/nodes', FlowTemplate>(`/oem/flow-templates/${id}/nodes`, { nodes, version })
  replaceFlowScopes = (id: number, departmentIds: number[], version: number) =>
    this.put<'PUT /oem/flow-templates/{id}/scopes', FlowTemplate>(
      `/oem/flow-templates/${id}/scopes`, { departmentIds, version } satisfies Api.FlowTemplateScopesUpdate)
  previewRouting = (userId: number) => this.get<'GET /oem/flow-templates/preview', RoutingPreview>('/oem/flow-templates/preview', { userId })
  approverOptions = (keyword?: string) => this.get<'GET /oem/approver-options', ApproverOption[]>('/oem/approver-options', { keyword })

  settings = (group: 'file' | 'notify') => group === 'file'
    ? this.get<'GET /oem/file-policies', SettingItem[]>('/oem/file-policies')
    : this.get<'GET /oem/notify-policies', SettingItem[]>('/oem/notify-policies')
  updateSettings = (group: 'file' | 'notify', items: SettingUpdateItem[]) => group === 'file'
    ? this.put<'PUT /oem/file-policies', SettingItem[]>('/oem/file-policies', { items } satisfies Api.OemSettingsUpdate)
    : this.put<'PUT /oem/notify-policies', SettingItem[]>('/oem/notify-policies', { items } satisfies Api.OemSettingsUpdate)

  auditLogs = (params: { page: number; pageSize: number; keyword?: string; action?: string; start?: string; end?: string;
    itemId?: number; fileId?: number; archiveVersion?: string; entryId?: number; workOrderNo?: string; vendorName?: string; actorName?: string }) =>
    this.get<'GET /oem/audit-logs', Page<AuditRow>>('/oem/audit-logs', params)

  // Shared organisation data used by approval-template scopes.
  departments = () => this.get<'GET /departments', DepartmentNode[]>('/departments')
  internalUsers = (keyword?: string) =>
    this.get<'GET /oem/internal-user-options', InternalUserOption[]>('/oem/internal-user-options', { keyword })
}
