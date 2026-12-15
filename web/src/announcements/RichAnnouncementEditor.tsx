import { useCallback, useEffect, useLayoutEffect, useRef, useState, type ReactNode } from 'react'
import {
  IconAlignCenter, IconAlignLeft, IconAlignRight, IconApps, IconArrowDown, IconArrowUp, IconBold, IconDragDotVertical,
  IconFontColors, IconImage, IconItalic, IconLink, IconMinus, IconOrderedList, IconQuote, IconRedo, IconStrikethrough,
  IconUnderline, IconUndo, IconUnorderedList,
} from '@arco-design/web-react/icon'
import type { Editor } from '@tiptap/core'
import { closeHistory } from '@tiptap/pm/history'
import { TableKit } from '@tiptap/extension-table'
import { EditorContent, useEditor } from '@tiptap/react'
import StarterKit from '@tiptap/starter-kit'
import { newClientUuid } from '../utils/clientUuid'
import { requestErrorMessage } from '../api/requestError'
import { ImageControlsContext, imageFormats, type ImageTask } from './richEditorImageContext'
import { UploadedImage, UploadPlaceholder } from './richEditorImageNodes'
import { BlockAlignment, type BlockAlign } from './richEditorAlign'
import { TEXT_COLORS, TextColor } from './richEditorColor'
import { dropSelectedBlock, editorDocument, moveSelectedBlock, persistedDocument, quoteContent, selectedBlock } from './richEditorBlocks'
import './richAnnouncementEditor.css'

interface Props {
  documentJson: string | null
  legacyBody: string
  disabled?: boolean
  onChange: (documentJson: string, plainText: string) => void
  uploadImage: (file: File, progress: (percent: number) => void, signal: AbortSignal, uploadKey: string) => Promise<number>
  loadImage: (id: number, signal: AbortSignal) => Promise<Blob>
  onUnfinishedChange: (count: number) => void
}

function allowedLink(value: string) {
  try { return ['https:', 'http:', 'mailto:'].includes(new URL(value).protocol) } catch { return false }
}

// Keep StarterKit's commands, paste rules and shortcuts, while making invalid
// quote children impossible in the editor schema, including pending images.
const AnnouncementKit = StarterKit.extend({
  addExtensions() {
    return (this.parent?.() ?? []).map(extension =>
      extension.name === 'blockquote' ? extension.extend({ content: quoteContent }) : extension)
  },
})

const extensions = [
  AnnouncementKit.configure({
    heading: { levels: [2, 3] },
    code: false, codeBlock: false,
    link: { openOnClick: false, autolink: false, linkOnPaste: false, isAllowedUri: allowedLink },
  }),
  TableKit, BlockAlignment, TextColor, UploadedImage, UploadPlaceholder,
]

function pendingImages(editor: Editor) {
  const found = new Map<string, number>()
  editor.state.doc.descendants((node, pos) => {
    if (node.type.name === 'pendingImage') found.set(node.attrs.key, pos)
  })
  return found
}

const dragType = 'application/x-yf-announcement-block'

export default function RichAnnouncementEditor(props: Props) {
  const latest = useRef(props)
  useLayoutEffect(() => { latest.current = props })
  const instance = useRef<Editor | null>(null)
  const taskMap = useRef(new Map<string, ImageTask>())
  const [tasks, setTasks] = useState<ReadonlyMap<string, ImageTask>>(new Map())
  const [link, setLink] = useState<string | null>(null)
  const [linkError, setLinkError] = useState('')
  const [palette, setPalette] = useState(false)
  const picker = useRef<HTMLInputElement>(null)
  const drag = useRef<{ from: number; doc: Editor['state']['doc'] } | null>(null)
  const load = useCallback((id: number, signal: AbortSignal) => latest.current.loadImage(id, signal), [])
  const [initialDoc] = useState(() => editorDocument(props.documentJson, props.legacyBody))

  const publishTasks = () => setTasks(new Map(taskMap.current))
  const runUpload = async (task: ImageTask) => {
    const signal = task.controller.signal
    try {
      const id = await latest.current.uploadImage(task.file, percent => {
        if (!signal.aborted) { task.percent = Math.round(percent); publishTasks() }
      }, signal, task.key)
      const current = instance.current
      if (!current || current.isDestroyed || signal.aborted) return
      const pos = pendingImages(current).get(task.key)
      if (pos == null) return
      const original = current.state.doc.nodeAt(pos)?.attrs.original
      const image = current.schema.nodes.image.create({ assetId: id, caption: original?.caption ?? '', width: original?.width ?? 100 })
      taskMap.current.delete(task.key)
      current.view.dispatch(current.state.tr.replaceWith(pos, pos + 1, image).setMeta('addToHistory', false))
      publishTasks()
    } catch (error) {
      if (!signal.aborted) { task.error = requestErrorMessage(error, '图片上传失败'); publishTasks() }
    }
  }

  function insertFiles(files: File[], at?: number, replacing = false) {
    const current = instance.current
    if (!current || !current.isEditable || !files.length) return
    const original = replacing && at != null ? current.state.doc.nodeAt(at)?.attrs : null
    const batch = files.map(file => ({ key: newClientUuid(), file, percent: 0, error: '', controller: new AbortController() }))
    const placeholders = batch.map(task => ({ type: 'pendingImage', attrs: { key: task.key, original } }))
    let { from, to } = at == null ? current.state.selection : { from: at, to: replacing ? at + 1 : at }
    if (from === to) {
      // At a quote boundary, place the image beside the quote. Splitting at
      // its first/last character otherwise leaves an empty quotation behind.
      const pos = current.state.doc.resolve(from)
      const depth = pos.depth - 1
      if (depth > 0 && pos.node(depth).type.name === 'blockquote') {
        if (from === pos.start(depth) + 1) from = to = pos.before(depth)
        else if (from === pos.end(depth) - 1) from = to = pos.after(depth)
      }
    }
    for (const task of batch) taskMap.current.set(task.key, task)
    const inserted = current.chain().command(({ tr }) => { closeHistory(tr); return true })
      .insertContentAt({ from, to }, placeholders).run()
    if (!inserted) {
      for (const task of batch) taskMap.current.delete(task.key)
      return
    }
    current.view.dispatch(closeHistory(current.state.tr))
    publishTasks()
    for (const task of batch) void runUpload(task)
  }

  const editor = useEditor({
    extensions, content: initialDoc, editable: !props.disabled, shouldRerenderOnTransaction: true,
    editorProps: {
      attributes: { role: 'textbox', 'aria-label': '公告正文', 'aria-multiline': 'true', class: 'rich-announcement-document' },
      handlePaste: (_view, event) => {
        const images = Array.from(event.clipboardData?.files ?? []).filter(file => file.type.startsWith('image/'))
        if (!images.length) return false
        insertFiles(images)
        return true
      },
      handleDrop: (view, event) => {
        const transfer = event.dataTransfer
        const current = instance.current
        if (!transfer || !current || !current.isEditable) return false
        if (transfer.types.includes(dragType) && drag.current) {
          const source = drag.current
          drag.current = null
          if (source.doc !== current.state.doc) return true
          dropSelectedBlock(current, source.from, event.target, event.clientY)
          return true
        }
        const images = Array.from(transfer.files).filter(file => file.type.startsWith('image/'))
        if (!images.length) return false
        const target = view.posAtCoords({ left: event.clientX, top: event.clientY })
        if (!target) return false
        insertFiles(images, target.pos)
        return true
      },
      handleDOMEvents: { dragover: (_view, event) => {
        if (!drag.current || !event.dataTransfer?.types.includes(dragType)) return false
        event.preventDefault()
        return true
      } },
    },
    onUpdate: ({ editor: current }) => {
      const pending = pendingImages(current)
      // Undo or deleting a selected range can also remove a live upload.
      for (const task of taskMap.current.values()) {
        if (!pending.has(task.key) && !task.controller.signal.aborted) {
          task.controller.abort()
          task.error = '上传已取消'
        }
      }
      latest.current.onUnfinishedChange(pending.size)
      latest.current.onChange(JSON.stringify(persistedDocument(current.getJSON())), current.state.doc.textBetween(0, current.state.doc.content.size, '\n').trim())
    },
  })
  useLayoutEffect(() => { instance.current = editor }, [editor])

  useEffect(() => { editor?.setEditable(!props.disabled, false) }, [editor, props.disabled])
  useEffect(() => {
    const uploads = taskMap.current
    return () => { for (const task of uploads.values()) task.controller.abort() }
  }, [])

  if (!editor) return null
  function tool(label: string, action: () => void, active?: boolean, unavailable = false) {
    return <button type="button" aria-pressed={active} disabled={props.disabled || unavailable}
      onMouseDown={e => e.preventDefault()} onClick={action}>{label}</button>
  }
  /** Icon-only toolbar button; the label is its accessible name and hover hint. */
  function icon(label: string, glyph: ReactNode, action: () => void, active?: boolean, unavailable = false) {
    return <button type="button" className="rich-tool-icon" aria-label={label} title={label} aria-pressed={active}
      disabled={props.disabled || unavailable} onMouseDown={e => e.preventDefault()} onClick={action}>{glyph}</button>
  }
  const divider = <span className="rich-toolbar-divider" aria-hidden />
  const activeColor = editor.getAttributes('textColor').color as string | undefined
  const block = selectedBlock(editor)
  const alignActive = (align: BlockAlign) =>
    editor.isActive('paragraph', { align }) || editor.isActive('heading', { align })
  // 居中、右对齐可以再点一次取消；左对齐等同于不设置。
  const setAlign = (align: BlockAlign) => {
    const next = align === 'left' || alignActive(align) ? null : align
    editor.chain().focus().updateAttributes('paragraph', { align: next }).updateAttributes('heading', { align: next }).run()
  }
  const insertLink = () => {
    const href = link?.trim() ?? ''
    if (!allowedLink(href)) { setLinkError('请输入完整的 http、https 或 mailto 链接'); return }
    if (editor.state.selection.empty && !editor.isActive('link')) {
      editor.chain().focus().insertContent({ type: 'text', text: href, marks: [{ type: 'link', attrs: { href } }] }).run()
    } else editor.chain().focus().extendMarkRange('link').setLink({ href }).run()
    setLink(null)
  }

  return <div className="rich-announcement-editor">
    <div role="toolbar" aria-label="正文排版" className="rich-announcement-toolbar">
      <select aria-label="段落样式" disabled={props.disabled}
        value={editor.isActive('heading', { level: 2 }) ? '2' : editor.isActive('heading', { level: 3 }) ? '3' : 'p'}
        onChange={e => e.target.value === 'p' ? editor.chain().focus().setParagraph().run()
          : editor.chain().focus().setHeading({ level: e.target.value === '2' ? 2 : 3 }).run()}>
        <option value="p">正文</option><option value="2">小标题</option><option value="3">次级标题</option>
      </select>
      {divider}
      {icon('加粗', <IconBold />, () => editor.chain().focus().toggleBold().run(), editor.isActive('bold'))}
      {icon('斜体', <IconItalic />, () => editor.chain().focus().toggleItalic().run(), editor.isActive('italic'))}
      {icon('下划线', <IconUnderline />, () => editor.chain().focus().toggleUnderline().run(), editor.isActive('underline'))}
      {icon('删除线', <IconStrikethrough />, () => editor.chain().focus().toggleStrike().run(), editor.isActive('strike'))}
      <button type="button" className="rich-tool-icon" aria-label="文字颜色" title="文字颜色" aria-expanded={palette}
        aria-pressed={!!activeColor} disabled={props.disabled} onMouseDown={e => e.preventDefault()} onClick={() => setPalette(open => !open)}>
        <IconFontColors style={activeColor ? { color: activeColor } : undefined} />
      </button>
      {divider}
      {icon('左对齐', <IconAlignLeft />, () => setAlign('left'), !alignActive('center') && !alignActive('right'))}
      {icon('居中', <IconAlignCenter />, () => setAlign('center'), alignActive('center'))}
      {icon('右对齐', <IconAlignRight />, () => setAlign('right'), alignActive('right'))}
      {divider}
      {icon('编号列表', <IconOrderedList />, () => editor.chain().focus().toggleOrderedList().run(), editor.isActive('orderedList'))}
      {icon('项目符号', <IconUnorderedList />, () => editor.chain().focus().toggleBulletList().run(), editor.isActive('bulletList'))}
      {icon('引用', <IconQuote />, () => editor.chain().focus().toggleBlockquote().run(), editor.isActive('blockquote'))}
      {icon('分割线', <IconMinus />, () => editor.chain().focus().setHorizontalRule().run())}
      {divider}
      {icon('表格', <IconApps />, () => editor.chain().focus().insertTable({ rows: 2, cols: 2, withHeaderRow: true }).run())}
      {icon('链接', <IconLink />, () => { setLink(editor.getAttributes('link').href ?? ''); setLinkError('') }, editor.isActive('link'))}
      <button type="button" className="rich-tool-icon" aria-label="插入图片" title="插入图片" disabled={props.disabled}
        onMouseDown={event => event.preventDefault()} onClick={() => picker.current?.click()}><IconImage /></button>
      {divider}
      {icon('撤销', <IconUndo />, () => editor.chain().focus().undo().run(), undefined, !editor.can().undo())}
      {icon('重做', <IconRedo />, () => editor.chain().focus().redo().run(), undefined, !editor.can().redo())}
      {divider}
      {icon('上移', <IconArrowUp />, () => moveSelectedBlock(editor, -1), undefined, block.index <= 0)}
      {icon('下移', <IconArrowDown />, () => moveSelectedBlock(editor, 1), undefined, block.index >= block.parent.childCount - 1)}
      <button type="button" draggable={!props.disabled} disabled={props.disabled || block.parent.childCount < 2}
        aria-label="拖动当前段落或步骤" title="选中段落、图片或编号步骤后，拖到目标位置"
        className="rich-tool-icon rich-block-grip"
        onDragEnd={() => { drag.current = null }}
        onDragStart={e => {
          drag.current = { from: editor.state.selection.from, doc: editor.state.doc }
          e.dataTransfer.setData(dragType, 'move')
          e.dataTransfer.effectAllowed = 'move'
        }}><IconDragDotVertical /></button>
    </div>
    {palette && <div className="rich-announcement-toolbar" role="toolbar" aria-label="文字颜色">
      {TEXT_COLORS.map(color => <button key={color.value} type="button" className="rich-color-swatch" aria-label={color.name}
        title={color.name} aria-pressed={activeColor === color.value} style={{ color: color.value }} disabled={props.disabled}
        onMouseDown={e => e.preventDefault()}
        onClick={() => { editor.chain().focus().setMark('textColor', { color: color.value }).run(); setPalette(false) }}>A</button>)}
      {tool('默认颜色', () => { editor.chain().focus().unsetMark('textColor').run(); setPalette(false) }, !activeColor)}
    </div>}
    {editor.isActive('table') && <div className="rich-announcement-toolbar" role="toolbar" aria-label="表格操作">
      {tool('增加行', () => editor.chain().focus().addRowAfter().run())}
      {tool('增加列', () => editor.chain().focus().addColumnAfter().run())}
      {tool('删除行', () => editor.chain().focus().deleteRow().run())}
      {tool('删除列', () => editor.chain().focus().deleteColumn().run())}
      {tool('移除表格', () => editor.chain().focus().deleteTable().run())}
    </div>}
    {link !== null && <div className="rich-announcement-toolbar">
      <input aria-label="链接地址" placeholder="https://" value={link} onChange={e => setLink(e.target.value)}
        onKeyDown={e => { if (e.key === 'Enter') { e.preventDefault(); insertLink() } }} />
      {tool('应用链接', insertLink)}{tool('移除链接', () => { editor.chain().focus().extendMarkRange('link').unsetLink().run(); setLink(null) })}
      {tool('取消', () => setLink(null))}
      {linkError && <span role="alert">{linkError}</span>}
    </div>}
    <input hidden type="file" ref={picker} aria-label="选择正文图片" multiple accept={imageFormats} onChange={e => {
      insertFiles(Array.from(e.target.files ?? []))
      e.target.value = ''
    }} />
    <ImageControlsContext.Provider value={{
      disabled: !!props.disabled, tasks, load, replace: (file, pos) => insertFiles([file], pos, true),
      retry: key => {
        const task = taskMap.current.get(key)
        if (!task || !task.error) return
        task.error = ''; task.percent = 0; task.controller = new AbortController()
        publishTasks()
        void runUpload(task)
      },
      remove: (key, pos) => {
        const node = editor.state.doc.nodeAt(pos)
        if (!node || node.attrs.key !== key) return
        taskMap.current.get(key)?.controller.abort()
        const tr = editor.state.tr
        if (node.attrs.original) tr.replaceWith(pos, pos + 1, editor.schema.nodes.image.create(node.attrs.original))
        else tr.delete(pos, pos + 1)
        editor.view.dispatch(tr)
      },
    }}>
      <EditorContent editor={editor} />
    </ImageControlsContext.Provider>
  </div>
}
