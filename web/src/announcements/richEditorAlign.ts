import { Extension } from '@tiptap/core'

export type BlockAlign = 'left' | 'center' | 'right'

export const blockAligns: readonly BlockAlign[] = ['left', 'center', 'right']

/** 段落和标题的对齐方式，保存为节点的 `align` 属性（后端按 left/center/right 校验）。 */
export const BlockAlignment = Extension.create({
  name: 'blockAlignment',
  addGlobalAttributes() {
    return [{
      types: ['paragraph', 'heading'],
      attributes: {
        align: {
          default: null,
          parseHTML: element => {
            const value = element.style.textAlign
            return blockAligns.includes(value as BlockAlign) ? value : null
          },
          renderHTML: attributes => attributes.align ? { style: `text-align: ${attributes.align}` } : {},
        },
      },
    }]
  },
})
