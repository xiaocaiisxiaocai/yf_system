import { Empty } from '@arco-design/web-react'
import ResizableTable from '../../../../components/ResizableTable'
import type { CompanyContact, Company, VendorAccount } from '../../../api/types'
import { useAccountsSection } from './AccountsPanel'
import { useContactsSection } from './ContactsPanel'

interface DirectoryPanelProps {
  company: Company
  showAccounts: boolean
  showContacts: boolean
  accountsRefreshVersion: number
  contactsRefreshVersion: number
  onAccountCreated: (company: Company) => Promise<void>
  onAccountStatusToggled: (company: Company, account: VendorAccount, nextStatus: 'ACTIVE' | 'DISABLED') => void
  onAccountDeleted: (company: Company, account: VendorAccount) => Promise<void>
  vendorEmails?: ReadonlySet<string>
  onContactsChanged: (synced?: boolean) => void
}

interface DirectoryRow {
  key: number
  account?: VendorAccount
  contact?: CompanyContact
  accountSpan: number
  contactSpan: number
}

/** One side with a single record spans every row of the other side, like a merged cell. */
function spanFor(own: number, other: number, index: number) {
  if (own === 1 && other > 1) return index === 0 ? other : 0
  return 1
}

export default function DirectoryPanel(props: DirectoryPanelProps) {
  const { company, showAccounts, showContacts } = props
  const accounts = useAccountsSection({
    company, enabled: showAccounts, refreshVersion: props.accountsRefreshVersion,
    onAccountCreated: props.onAccountCreated, onAccountStatusToggled: props.onAccountStatusToggled, onAccountDeleted: props.onAccountDeleted,
  })
  const contacts = useContactsSection({
    company, vendorEmails: props.vendorEmails, enabled: showContacts, refreshVersion: props.contactsRefreshVersion, onChanged: props.onContactsChanged,
  })

  const accountRows = showAccounts ? accounts.rows : []
  const contactRows = showContacts ? contacts.rows : []
  const count = Math.max(accountRows.length, contactRows.length)
  const rows: DirectoryRow[] = Array.from({ length: count }, (_, index) => ({
    key: index,
    account: accountRows[index === 0 || accountRows.length > 1 ? index : -1],
    contact: contactRows[index === 0 || contactRows.length > 1 ? index : -1],
    accountSpan: spanFor(accountRows.length, contactRows.length, index),
    contactSpan: spanFor(contactRows.length, accountRows.length, index),
  }))

  const side = (columns: Array<Record<string, unknown>>, pick: 'account' | 'contact', span: 'accountSpan' | 'contactSpan') =>
    columns.map((column) => {
      const render = column.render as (value: unknown, row: unknown) => React.ReactNode
      return {
        ...column,
        fixed: undefined,
        // Arco reads a cell's rowSpan from the render result (a span of 0 hides the cell); `onCell` is ignored for it.
        render: (_: unknown, row: DirectoryRow) => ({
          children: row[pick] ? render(_, row[pick]) : null,
          props: { rowSpan: row[span] },
        }),
      }
    })
  const columns = [
    ...(showAccounts ? side(accounts.columns as Array<Record<string, unknown>>, 'account', 'accountSpan') : []),
    ...(showContacts ? side(contacts.columns as Array<Record<string, unknown>>, 'contact', 'contactSpan') : []),
  ]
  const loading = (showAccounts && accounts.loading) || (showContacts && contacts.loading)

  return (
    <section className="oem-subpanel oem-directory-panel" aria-label="账号与联络人">
      <div className="oem-subpanel-head">
        {showAccounts && accounts.title}
        {showContacts && contacts.title}
      </div>
      <div className="oem-subpanel-body">
        {showAccounts && accounts.notices}
        {showContacts && contacts.notices}
        <ResizableTable tableId="oem-company-directory" className="account-table oem-account-table" size="small" rowKey="key"
          loading={loading} data={rows} pagination={false}
          scroll={{ x: (showAccounts ? 604 : 0) + (showContacts ? 588 : 0) }}
          noDataElement={<Empty description="暂无账号或联络人" />} columns={columns as never} />
        {showAccounts && accounts.modal}
        {showContacts && contacts.modal}
      </div>
    </section>
  )
}
