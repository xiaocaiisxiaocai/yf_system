import { Mark } from '@tiptap/core'

/** The only text colours an announcement may use; the server accepts exactly these values. */
export const TEXT_COLORS = [
  { name: '红色', value: '#d92d20' },
  { name: '橙色', value: '#e8590c' },
  { name: '绿色', value: '#2f9e44' },
  { name: '蓝色', value: '#165dff' },
  { name: '灰色', value: '#86909c' },
] as const

export function isTextColor(value: unknown): value is string {
  return TEXT_COLORS.some(color => color.value === value)
}

/** Colour of a text run, limited to {@link TEXT_COLORS}; anything else is dropped. */
export const TextColor = Mark.create({
  name: 'textColor',
  addAttributes() {
    return {
      color: {
        default: null,
        parseHTML: element => {
          const value = element.getAttribute('data-color')
          return isTextColor(value) ? value : null
        },
        renderHTML: attributes => isTextColor(attributes.color)
          ? { 'data-color': attributes.color, style: `color: ${attributes.color}` } : {},
      },
    }
  },
  parseHTML() {
    return [{ tag: 'span[data-color]', getAttrs: element => isTextColor(element.getAttribute('data-color')) ? null : false }]
  },
  renderHTML({ HTMLAttributes }) {
    return ['span', HTMLAttributes, 0]
  },
})
