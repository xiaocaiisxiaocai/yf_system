import { Select, TreeSelect } from '@arco-design/web-react'
import { SCOPE_LABELS, type ScopeDraft } from './dataScope'

export interface OrgTreeOption { key: string; title: string; value: string; children?: OrgTreeOption[] }

/** 一个业务域的范围：默认项 + 四个取值；选“指定组织”时再挑组织（含其下级）。 */
export default function ScopeSelect({ label, value, onChange, defaultLabel, orgs, loading, disabled }: {
  label: string
  value: ScopeDraft | undefined
  onChange: (next: ScopeDraft) => void
  /** 空值（跟随默认）的文字。 */
  defaultLabel: string
  orgs: OrgTreeOption[]
  loading?: boolean
  disabled?: boolean
}) {
  const draft = value ?? { scope: '', orgIds: [] }
  return (
    <div style={{ display: 'flex', flexDirection: 'column', gap: 4, minWidth: 0, width: '100%' }}>
      <Select aria-label={label} value={draft.scope} loading={loading} disabled={disabled}
        onChange={(scope) => onChange({ ...draft, scope })}>
        <Select.Option value="">{defaultLabel}</Select.Option>
        {Object.entries(SCOPE_LABELS).map(([code, text]) => <Select.Option key={code} value={code}>{text}</Select.Option>)}
      </Select>
      {draft.scope === 'ORGS' && (
        <TreeSelect
          aria-label={`${label}的组织`}
          multiple
          treeCheckStrictly
          allowClear
          showSearch
          filterTreeNode={(input, node) => String(node.props?.title ?? '').toLowerCase().includes(input.trim().toLowerCase())}
          disabled={disabled}
          placeholder="选择组织（含下级）"
          maxTagCount={2}
          treeData={orgs}
          value={draft.orgIds.map(String)}
          onChange={(ids: string[]) => onChange({ ...draft, orgIds: ids.map(Number) })}
        />
      )}
    </div>
  )
}
