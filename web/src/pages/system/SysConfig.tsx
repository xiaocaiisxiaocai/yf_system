import { Card, Spin, Tabs } from '@arco-design/web-react'
import { useNavigate } from 'react-router-dom'
import { useUrlTab } from '../../hooks/useUrlTab'
import http from '../../api/client'
import { fmtTime } from '../../api/types'
import { renderMailSettingsPanel } from './components/MailSettingsPanel'
import { renderSystemConfigTable } from './components/SystemConfigTable'
import { useSystemConfig } from './hooks/useSystemConfig'
import LoadError from '../../components/LoadError'
import { useAuth } from '../../store/auth'
import StorageLocationsPanel from './components/StorageLocationsPanel'
import DatabaseBackupPanel from './components/DatabaseBackupPanel'
import { useMemo, useState } from 'react'
import { OemApi } from '../../oem/api/OemApi'
import OemMailRulesPanel from '../../oem/components/OemMailRulesPanel'

export default function SysConfig({ storageOnly = false }: { storageOnly?: boolean }) {
  return (
    <Card className="page-card page-card--table system-page">
      <h1 className="visually-hidden">{storageOnly ? '存储位置' : '系统参数'}</h1>
      {storageOnly ? (
        <Tabs className="system-config-tabs" defaultActiveTab="storage">
          <Tabs.TabPane key="storage" title="存储位置"><StorageLocationsPanel /></Tabs.TabPane>
        </Tabs>
      ) : <ConfigurationTabs />}
    </Card>
  )
}

const CONFIG_TABS = ['system', 'smtp', 'mail-rules', 'storage', 'backup'] as const
type ConfigTab = (typeof CONFIG_TABS)[number]

function ConfigurationTabs() {
  const navigate = useNavigate()
  const canManageConfig = useAuth().hasPerm('config:manage')
  const canManageMail = useAuth().hasPerm('mail:manage')
  const state = useSystemConfig(http, { config: canManageConfig, mail: canManageMail })
  const canManageStorage = useAuth().hasPerm('storage:manage')
  const canManageBackup = useAuth().hasPerm('backup:manage')
  const canManageOemNotify = useAuth().hasPerm('oem:notify_manage')
  const [rulesBusiness, setRulesBusiness] = useState<'robot' | 'oem'>('robot')
  // Robot 邮件规则要读邮件状态（mail:manage），保存走系统参数接口（config:manage）；ODM/OEMA 规则另有权限。
  const robotRules = canManageMail && canManageConfig
  const visibleTabs = useMemo(() => {
    const allowed: Record<ConfigTab, boolean> = {
      system: canManageConfig,
      smtp: canManageMail,
      'mail-rules': robotRules || canManageOemNotify,
      storage: canManageStorage,
      backup: canManageBackup,
    }
    return CONFIG_TABS.filter((key) => allowed[key])
  }, [canManageConfig, canManageMail, robotRules, canManageOemNotify, canManageStorage, canManageBackup])
  const [tab, setTab] = useUrlTab(visibleTabs)
  const oemApi = useMemo(() => new OemApi(http), [])

  const systemPanel = renderSystemConfigTable({
    configs: state.configs,
    editing: state.editing,
    dirty: state.dirty,
    dirtyKeys: state.dirtyKeys,
    saving: state.saving,
    formatTime: fmtTime,
    onReset: () => state.setEditing({}),
    onSave: state.save,
    onSetValue: state.setValue,
  })

  const mailPanelProps = {
    mail: state.mail,
    smtp: state.smtp,
    smtpDraft: state.smtpDraft,
    smtpPassword: state.smtpPassword,
    smtpSaving: state.smtpSaving,
    smtpDirty: state.smtpDirty,
    smtpIdentityChanged: state.smtpIdentityChanged,
    notificationDraft: state.notificationDraft,
    notificationSaving: state.notificationSaving,
    notificationDirty: state.notificationDirty,
    formatTime: fmtTime,
    onSmtpDraftChange: state.setSmtpDraft,
    onSmtpPasswordChange: state.setSmtpPassword,
    onNotificationDraftChange: state.updateNotificationDraft,
    onCancelSmtp: () => {
      state.setSmtpDraft(state.smtp)
      state.setSmtpPassword('')
    },
    onCancelNotifications: state.cancelNotifications,
    onSaveSmtp: state.saveSmtp,
    onTested: state.refreshMailStatus,
    onSaveNotifications: state.saveNotifications,
    onViewLogs: () => navigate('/logs'),
    robotRules,
    rulesBusiness,
    onRulesBusinessChange: setRulesBusiness,
    oemRules: canManageOemNotify ? <OemMailRulesPanel api={oemApi} /> : undefined,
  }
  const smtpPanel = renderMailSettingsPanel(mailPanelProps)
  const reminderPanel = renderMailSettingsPanel(mailPanelProps, 'rules')

  if (state.loadError) return <LoadError onRetry={state.load} />
  if (state.loading) return <Spin loading style={{ display: 'flex', alignItems: 'center', justifyContent: 'center', width: '100%', minHeight: 120 }} />

  return (
    <Tabs key={visibleTabs.join()} className="system-config-tabs" activeTab={tab} onChange={(key) => setTab(key as ConfigTab)}>
      {visibleTabs.includes('system') && <Tabs.TabPane key="system" title="系统参数">{systemPanel}</Tabs.TabPane>}
      {visibleTabs.includes('smtp') && <Tabs.TabPane key="smtp" title="SMTP 配置">{smtpPanel}</Tabs.TabPane>}
      {visibleTabs.includes('mail-rules') && <Tabs.TabPane key="mail-rules" title="邮件提醒规则">{reminderPanel}</Tabs.TabPane>}
      {canManageStorage && (
        <Tabs.TabPane key="storage" title="存储位置"><StorageLocationsPanel /></Tabs.TabPane>
      )}
      {canManageBackup && (
        <Tabs.TabPane key="backup" title="数据库备份"><DatabaseBackupPanel /></Tabs.TabPane>
      )}
    </Tabs>
  )
}
