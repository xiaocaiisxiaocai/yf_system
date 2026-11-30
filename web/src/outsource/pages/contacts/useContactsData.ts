import { useCallback, useEffect, useRef, useState } from 'react'
import http from '../../../api/client'
import type { MatrixResponse, PeopleResponse } from './shared'

/** 加载联络总表；有管理权限且含人员列时再加载人员主数据。后发的请求会让先发的结果作废。 */
export function useContactsData() {
  const [matrix, setMatrix] = useState<MatrixResponse | null>(null)
  const [peopleData, setPeopleData] = useState<PeopleResponse | null>(null)
  const [loading, setLoading] = useState(true)
  const [error, setError] = useState(false)
  const seqRef = useRef(0)

  const reload = useCallback(async () => {
    const seq = ++seqRef.current
    setLoading(true)
    setError(false)
    try {
      const matRes = await http.get<MatrixResponse>('/outsource/contacts')
      if (seq !== seqRef.current) return
      const pplRes = matRes.data.canManage && matRes.data.columns.some(column => column.dataType === 'PERSON')
        ? await http.get<PeopleResponse>('/outsource/contacts/people')
        : null
      if (seq === seqRef.current) {
        setMatrix(matRes.data)
        setPeopleData(pplRes?.data ?? null)
      }
    } catch {
      if (seq === seqRef.current) setError(true)
    } finally {
      if (seq === seqRef.current) setLoading(false)
    }
  }, [])

  useEffect(() => {
    let active = true
    void Promise.resolve().then(() => { if (active) void reload() })
    return () => { active = false; seqRef.current += 1 }
  }, [reload])

  return { matrix, peopleData, loading, error, reload }
}
