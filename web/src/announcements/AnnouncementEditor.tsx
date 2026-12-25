import { useCallback, useDeferredValue, useRef, useState } from 'react'
import { Alert, Button, Form, Input, Message, Modal, Radio, Select, Space } from '@arco-design/web-react'
import { requestErrorMessage } from '../api/requestError'
import { useAuth } from '../store/auth'
import { managementApi, type DraftValues, type ManageDetail, type ManageOptions } from './managementApi'
import { ANNOUNCEMENT_PERMISSIONS } from './announcementPermissions'
import { internalAudience } from './managementLabels'
import RichAnnouncementEditor from './RichAnnouncementEditor'
import AnnouncementRichBody from './AnnouncementRichBody'
import AnnouncementAttachmentsEditor, { type AttachmentEntry } from './AnnouncementAttachmentsEditor'
import { confirmUploadLeave } from '../components/uploadLeave'
import { hasActiveUpload } from '../components/uploadActivity'
import { announcementUploads, validateAnnouncementFile, type AnnouncementAsset, type UploadKind } from './announcementUpload'
import { loadAnnouncementAsset } from './announcementAssetContent'
import { newClientUuid } from '../utils/clientUuid'
import { documentHasImage, matchesSavedDraft, type DraftPayload } from './announcementDraft'
import { loadLastAudience, saveLastAudience } from './announcementAudience'
import { editorDocument } from './richEditorBlocks'

interface Props {
  source?: ManageDetail
  copy: boolean
  options: ManageOptions
  onClose: () => void
  onSaved: () => void
}

/** Label and value on one line for the short fields (issuer, audience radios). */
const PREVIEW_KEY = 'yf:announcement-compose-preview'

const inline = { layout: 'horizontal', labelAlign: 'left', labelCol: { flex: '128px' }, wrapperCol: { flex: '1' } } as const

interface PreviewProps {
  values: DraftValues
  issuer: string | null
  departmentNames: string[]
  externalAudience: string
  emptyCompanyNames: string[]
  announcementId: number | null
  assets: AnnouncementAsset[]
}

/**
 * 延迟值只放在预览里：它会触发可中断的渲染，放在编辑器上会让其中的下拉框一起重绘，
 * 撞上 React 18 丢更新的缺陷后弹层点不动（见 AppRouter）。
 */
function ComposePreview({ values, issuer, departmentNames, externalAudience, emptyCompanyNames, announcementId, assets }: PreviewProps) {
  const shown = useDeferredValue(values)
  return <aside className="announcement-compose-pane announcement-compose-preview" aria-label="实时预览">
    <h3 className="announcement-title">{shown.title || '（未填写标题）'}</h3>
    <dl className="announcement-metadata">
      <dt>发布部门</dt><dd>{issuer}</dd>
      <dt>内部可见</dt><dd>{internalAudience(shown.internalScope, issuer, departmentNames)}</dd>
      <dt>外部可见</dt><dd>{externalAudience}</dd>
    </dl>
    {emptyCompanyNames.length > 0 && <Alert type="warning" content={'暂无可登录账号：' + emptyCompanyNames.join('、')} />}
    <AnnouncementRichBody announcementId={announcementId} access="manage" body={shown.body} documentJson={shown.documentJson} assets={assets} />
  </aside>
}

export default function AnnouncementEditor({ source, copy, options, onClose, onSaved }: Props) {
  const userId = useAuth(state => state.user?.id)
  const canExternal = useAuth(state => state.permissions.includes(ANNOUNCEMENT_PERMISSIONS.external))
  const [values, setValues] = useState<DraftValues>(() => {
    // New notices are internal by default. Never copy a vendor audience without current external permission.
    const last = source ? null : loadLastAudience(userId, options)
    return {
      title: source?.title ?? '', body: source?.body ?? '',
      // A copy can be published without a single edit. Use the same normalized
      // document in its first save, the preview and the rich-text editor.
      documentJson: source?.documentJson ? JSON.stringify(editorDocument(source.documentJson, source.body)) : null,
      internalScope: source?.internalScope ?? last?.internalScope ?? 'OWN',
      externalScope: canExternal ? source?.externalScope ?? null : null,
      departmentIds: source?.departments.map(item => item.id) ?? last?.departmentIds ?? [],
      companyIds: canExternal ? source?.companies.map(item => item.id) ?? last?.companyIds ?? [] : [],
    }
  })
  const [confirming, setConfirming] = useState(false)
  const [previewOpen, setPreviewOpen] = useState(() => {
    try { return window.localStorage.getItem(PREVIEW_KEY) !== 'hidden' } catch { return true }
  })
  const togglePreview = () => setPreviewOpen(open => {
    try { window.localStorage.setItem(PREVIEW_KEY, open ? 'hidden' : 'shown') } catch { /* 不能存储时只在本次生效 */ }
    return !open
  })
  const [discarding, setDiscarding] = useState(false)
  const [error, setError] = useState('')
  const [saving, setSaving] = useState(false)
  const lock = useRef(false)
  const saved = useRef<ManageDetail | undefined>(copy ? undefined : source)
  const creating = useRef<Promise<ManageDetail> | null>(null)
  const createKey = useRef<string | null>(null)
  const savedPayload = useRef('')
  const uncertainUpdate = useRef<{ version: number; draft: DraftPayload } | null>(null)
  const [assetOwnerId, setAssetOwnerId] = useState(source?.id ?? null)
  const [images, setImages] = useState<AnnouncementAsset[]>(() => source?.assets?.filter(a => a.kind === 'IMAGE') ?? [])
  const [attachments, setAttachments] = useState<AttachmentEntry[]>(() => source?.assets?.filter(a => a.kind === 'ATTACHMENT')
    .map(asset => ({ key: 'asset-' + asset.id, status: 'ready' as const, asset })) ?? [])
  const draftSignature = JSON.stringify([values, images.map(image => image.id), attachments.map(entry => entry.key)])
  const [initial] = useState(draftSignature)
  const [unfinishedImages, setUnfinishedImages] = useState(0)
  const readyAttachments = attachments.flatMap(entry => entry.status === 'ready' ? [entry.asset] : [])
  const unfinishedFiles = unfinishedImages + attachments.length - readyAttachments.length
  const [issuer, setIssuer] = useState(options.departmentName)
  const [issuerId, setIssuerId] = useState(options.departmentId)
  const departments = options.departments.filter(item => values.departmentIds.includes(item.id))
  const companies = values.externalScope === 'ALL' ? options.companies
    : values.externalScope === 'SELECTED' ? options.companies.filter(item => values.companyIds.includes(item.id)) : []
  const missingDepartments = values.departmentIds.filter(id => !departments.some(item => item.id === id))
  const missingCompanies = values.companyIds.filter(id => !options.companies.some(item => item.id === id))
  const emptyCompanies = companies.filter(item => item.accountCount === 0)
  const change = (fields: Partial<DraftValues>) => {
    setError('')
    setValues(current => ({ ...current, ...fields }))
  }
  function payload(): DraftPayload {
    return {
      ...values, title: values.title.trim(), body: values.body.trim(),
      attachmentIds: readyAttachments.map(asset => asset.id),
      departmentIds: values.internalScope === 'SELECTED' ? values.departmentIds : [],
      companyIds: values.externalScope === 'SELECTED' ? values.companyIds : [],
    }
  }
  // Concurrent paste/drop/attachment uploads share one draft. A failed upload never discards a created draft.
  function ensureDraft(draft: DraftPayload): Promise<ManageDetail> {
    if (saved.current) return Promise.resolve(saved.current)
    if (!creating.current) {
      const isRetry = createKey.current !== null
      createKey.current ??= newClientUuid()
      creating.current = managementApi.create({ ...draft, createKey: createKey.current, copyFromId: copy ? source?.id : null }).then(result => {
        if (result.status !== 'DRAFT') throw new Error('该草稿已发布或下架，请关闭编辑窗口后刷新')
        if (isRetry && result.version > 1) throw new Error('草稿已在其他窗口变更，请重新打开后编辑')
        saved.current = result
        // A retry may have recovered the earlier version after its response was lost.
        savedPayload.current = isRetry ? '' : JSON.stringify(draft)
        setAssetOwnerId(result.id)
        return result
      }).finally(() => { creating.current = null })
    }
    return creating.current
  }
  async function upload(kind: UploadKind, file: File, key: string, signal: AbortSignal, progress: (percent: number) => void) {
    validateAnnouncementFile(file, kind)
    const draft = await ensureDraft(payload())
    signal.throwIfAborted()
    return announcementUploads.send(draft.id, kind, file, key, signal, progress)
  }
  const loadImage = useCallback((id: number, signal: AbortSignal) => {
    const owner = saved.current?.id ?? source?.id
    if (!owner) return Promise.reject(new Error('公告草稿尚未建立'))
    return loadAnnouncementAsset(owner, id, signal, { thumbnail: true })
  }, [source?.id])
  const validation = () => {
    if (unfinishedFiles) return '请先完成上传，或移除未完成的文件'
    if (!values.title.trim()) return '请填写公告标题'
    if (!values.body.trim() && !readyAttachments.length && !documentHasImage(values.documentJson)) return '请填写正文、插入图片或添加附件'
    if (!issuerId) return '请先确定发布部门，再发布公告'
    if (values.internalScope === 'SELECTED' && (!departments.length || missingDepartments.length)) return '请选择有效的内部部门'
    if (values.externalScope && !canExternal) return '对外发布权限已变更，请重新打开公告'
    if (values.externalScope && (!companies.length || (values.externalScope === 'SELECTED' && missingCompanies.length)))
      return '至少需要选择一家启用的 ODM/OEMA 公司'
    return ''
  }
  const submit = () => {
    const reason = validation()
    setError(reason)
    if (!reason) setConfirming(true)
  }
  const dirty = draftSignature !== initial
  const externalAudience = !values.externalScope ? '不对外发布' : `${values.externalScope === 'ALL' ? '全部' : '指定'} ODM/OEMA 公司（${companies.length} 家）`
  const audience = `内部：${internalAudience(values.internalScope, issuer, departments.map(item => item.name))}，外部：${externalAudience}`
  const publish = async () => {
    if (lock.current) return
    const reason = validation()
    if (reason) { setError(reason); return }
    lock.current = true
    setSaving(true)
    setError('')
    try {
      const draft = payload()
      const serialized = JSON.stringify(draft)
      let detail = await ensureDraft(draft)
      if (uncertainUpdate.current) {
        const sent = uncertainUpdate.current
        detail = await managementApi.detail(detail.id, new AbortController().signal)
        if (detail.status !== 'DRAFT') throw new Error('草稿状态已变化，请重新打开')
        if (detail.version !== sent.version) {
          if (detail.version !== sent.version + 1 || !matchesSavedDraft(detail, sent.draft))
            throw new Error('草稿已在其他窗口变更，当前编辑内容已保留，请先核对')
          savedPayload.current = JSON.stringify(sent.draft)
        }
        saved.current = detail
        uncertainUpdate.current = null
      }
      if (serialized !== savedPayload.current) {
        try {
          detail = await managementApi.update(detail.id, { ...draft, version: detail.version })
        } catch (cause) {
          const status = (cause as { response?: { status?: number } } | null)?.response?.status
          if (status === undefined || status === 408 || status >= 500) uncertainUpdate.current = { draft, version: detail.version }
          throw cause
        }
        saved.current = detail
        savedPayload.current = serialized
      }
      if ((detail.departmentId !== issuerId || detail.departmentName !== issuer)) {
        setIssuerId(detail.departmentId)
        setIssuer(detail.departmentName)
        setError('发布部门已变化，请重新核对署名和内部范围后确认发布')
        return
      }
      await managementApi.publish(detail.id, detail.version)
      saveLastAudience(userId, draft)
      Message.success('公告已发布')
      onSaved()
    } catch (e) {
      setError(requestErrorMessage(e, '发布失败，请核对后重试'))
    } finally {
      lock.current = false
      setSaving(false)
    }
  }
  const cancel = () => {
    if (lock.current) return
    if (dirty) { setDiscarding(true); return }
    leave()
  }
  const leave = () => {
    // 编辑器关闭会中止仍在上传的图片和附件，进行中时先二次确认。
    if (hasActiveUpload()) { confirmUploadLeave(cancelNow); return }
    cancelNow()
  }
  // The draft row only stages uploads. Leaving without publishing drops it; if the delete fails the hourly cleanup does.
  const cancelNow = () => {
    const staged = creating.current ?? (saved.current ? Promise.resolve(saved.current) : null)
    if (!staged) { onClose(); return }
    lock.current = true
    setSaving(true)
    void staged.then(row => managementApi.remove(row.id)).catch(() => undefined).finally(onClose)
  }
  const title = copy ? '复制为新公告' : '新建公告'
  return <Modal className="announcement-dialog announcement-dialog--compose" title={title} visible onCancel={cancel} style={{ width: 'min(1180px, 96vw)' }}
    maskClosable={false} escToExit={!saving} closable={!saving}
    footer={<div className="announcement-compose-footer">
      <Button type="text" onClick={togglePreview}>{previewOpen ? '收起预览' : '显示预览'}</Button>
      <Space><Button disabled={saving} onClick={cancel}>取消</Button>
        <Button type="primary" disabled={saving} onClick={submit}>发布</Button></Space>
    </div>}>
    {error && !confirming && <div role="alert" className="announcement-form-error"><Alert type="error" content={error} /></div>}
    <div className={`announcement-compose${previewOpen ? '' : ' is-preview-hidden'}`}><div className="announcement-compose-pane"><Form layout="vertical" disabled={saving}>
      <Form.Item {...inline} label="发布部门"><span>{issuer || '未确定部门，请先设置账号所属部门'}</span></Form.Item>
      <Form.Item label="公告标题" required><Input aria-label="公告标题" maxLength={200} value={values.title} onChange={title => change({ title })} /></Form.Item>
      <Form.Item label="公告正文">
        <RichAnnouncementEditor documentJson={values.documentJson} legacyBody={values.body} disabled={saving}
          onChange={(documentJson, body) => change({ documentJson, body })} onUnfinishedChange={setUnfinishedImages} loadImage={loadImage}
          uploadImage={async (file, progress, signal, key) => {
            const asset = await upload('IMAGE', file, key, signal, progress)
            if (!signal.aborted) setImages(current => current.some(a => a.id === asset.id) ? current : [...current, asset])
            return asset.id
          }} />
      </Form.Item>
      <Form.Item label="附件">
        <AnnouncementAttachmentsEditor announcementId={assetOwnerId} entries={attachments} setEntries={setAttachments} disabled={saving}
          upload={(file, key, signal, progress) => upload('ATTACHMENT', file, key, signal, progress)} />
      </Form.Item>
      <Form.Item {...inline} label="内部可见范围" required><Radio.Group value={values.internalScope} onChange={internalScope => change({ internalScope })}>
        <Radio value="OWN">本部门</Radio><Radio value="ALL">全体内部人员</Radio><Radio value="SELECTED">指定部门</Radio>
      </Radio.Group></Form.Item>
      {values.internalScope === 'SELECTED' && <Form.Item label="指定部门" required>
        <Select mode="multiple" showSearch allowClear aria-label="指定部门" placeholder="选择部门（含下属课别）"
          options={[...options.departments.map(item => ({ value: item.id, label: item.name })),
            ...missingDepartments.map(id => ({ value: id, label: (source?.departments.find(item => item.id === id)?.name ?? id) + '（已停用）' }))]}
          value={values.departmentIds} onChange={departmentIds => change({ departmentIds })} />
      </Form.Item>}
      {canExternal && <Form.Item {...inline} label="外部可见范围" required>
        <Radio.Group value={values.externalScope ?? 'NONE'} onChange={value => change({ externalScope: value === 'NONE' ? null : value })}>
          <Radio value="NONE">不对外发布</Radio><Radio value="ALL">全部 ODM/OEMA 公司</Radio><Radio value="SELECTED">指定 ODM/OEMA 公司</Radio>
        </Radio.Group>
      </Form.Item>}
      {canExternal && values.externalScope === 'SELECTED' && <Form.Item label="接收公司" required>
        <Select mode="multiple" showSearch allowClear aria-label="接收公司" placeholder="搜索并选择 ODM/OEMA 公司"
          options={[...options.companies.map(item => ({ value: item.id, label: item.accountCount ? item.name : item.name + '（暂无可登录账号）' })),
            ...missingCompanies.map(id => ({ value: id, label: (source?.companies.find(item => item.id === id)?.name ?? id) + '（已停用）' }))]}
          value={values.companyIds} onChange={companyIds => change({ companyIds })} />
      </Form.Item>}
    </Form></div>
    {previewOpen && <ComposePreview values={values} issuer={issuer} departmentNames={departments.map(item => item.name)}
      externalAudience={externalAudience} emptyCompanyNames={emptyCompanies.map(item => item.name)}
      announcementId={assetOwnerId} assets={[...images, ...readyAttachments]} />}</div>
    <Modal title="确认发布公告？" visible={confirming} okText="确认发布" cancelText="返回编辑" confirmLoading={saving}
      maskClosable={false} closable={!saving} onCancel={() => { if (!lock.current) setConfirming(false) }} onOk={() => void publish()}>
      <p>《{values.title.trim()}》将发布给：</p>
      <p>{audience}</p>
      {values.externalScope && <p>接收公司　{companies.map(item => item.name).join('、')}</p>}
      {values.externalScope === 'ALL' && <p>后续加入的厂商也能看到这条公告。</p>}
      {readyAttachments.length > 0 && <p>附件（{readyAttachments.length}）　{readyAttachments.map(asset => asset.fileName).join('、')}</p>}
      {error && <div role="alert" className="announcement-form-error"><Alert type="error" content={error} /></div>}
      {emptyCompanies.length > 0 && <Alert type="warning" content={'暂无可登录账号：' + emptyCompanies.map(item => item.name).join('、')} />}
    </Modal>
    <Modal title="放弃未发布的内容？" visible={discarding} okText="放弃并关闭" cancelText="继续编辑" okButtonProps={{ status: 'danger' }}
      onCancel={() => setDiscarding(false)} onOk={() => { setDiscarding(false); leave() }}>
      公告尚未发布，关闭后已填写的内容不会保留。
    </Modal>
  </Modal>
}
