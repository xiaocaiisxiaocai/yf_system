import { useRef, useState } from 'react'
import { Form, Input, Message, Modal } from '@arco-design/web-react'
import { isVersionConflict } from '../../../../api/versionConflict'
import EnterSubmit from '../../../../components/EnterSubmit'
import type { Company } from '../../../api/types'
import { useOem } from '../../../OemContext'
import { useDiscardGuard } from '../../../../hooks/useDiscardGuard'

/** 新增（company 为空）或编辑厂商。 */
export default function CompanyFormDialog({ company, onClose, onSaved }: {
  company: Company | null
  onClose: () => void
  /** 保存成功后由页面刷新列表；新建时带回新厂商以便直接维护账号与联络人。 */
  onSaved: (created?: Company) => Promise<void>
}) {
  const { api } = useOem()
  const [form] = Form.useForm()
  const confirmDiscard = useDiscardGuard(form)
  const [saving, setSaving] = useState(false)
  const saveInFlight = useRef(false)

  const save = async () => {
    if (saveInFlight.current) return
    saveInFlight.current = true
    try {
      const values = await form.validate().catch(() => null)
      if (!values) return
      setSaving(true)
      let created: Company | undefined
      if (company) {
        await api.updateCompany(company.id, { ...values, expectedVersion: company.version })
      } else {
        created = await api.createCompany(values)
      }
      Message.success('已保存')
      onClose()
      await onSaved(created)
    } catch (error) {
      // 请求层已提示错误；别人先改过时刷新列表，对话框和输入保留。
      if (!isVersionConflict(error)) throw error
      await onSaved()
    } finally {
      saveInFlight.current = false
      setSaving(false)
    }
  }

  return (
    <Modal
      title={company ? '编辑厂商' : '新增厂商'}
      visible
      confirmLoading={saving}
      closable={!saving}
      maskClosable={!saving}
      escToExit={!saving}
      cancelButtonProps={{ disabled: saving }}
      onCancel={() => { if (!saving) confirmDiscard(onClose) }}
      onOk={save}
      unmountOnExit
    >
      <Form onSubmit={() => void save()} form={form} layout="vertical" initialValues={company ? { name: company.name, remark: company.remark } : undefined}>
        <Form.Item field="name" label="厂商名称" rules={[{ required: true, message: '请输入厂商名称' }, { maxLength: 128, message: '厂商名称最多 128 个字符' }]}><Input autoFocus /></Form.Item>
        <Form.Item field="remark" label="备注"><Input.TextArea maxLength={512} /></Form.Item>
        <EnterSubmit />
      </Form>
    </Modal>
  )
}
