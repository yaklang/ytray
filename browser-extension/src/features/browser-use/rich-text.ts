import MarkdownIt from 'markdown-it'
import { ExtensionError } from '@/shared/errors'

// No raw HTML, external image loads, local paths or clipboard access. Images
// must go through the independently authorized file tool.
const parser = new MarkdownIt({ html: false, linkify: false, typographer: false })
// Some rich-text importers recognize the font but flatten the code tag.
// Keep both signals and let MarkdownIt perform the escaping.
const renderInlineCode = parser.renderer.rules.code_inline!
parser.renderer.rules.code_inline = (tokens, index, options, env, renderer) => {
  tokens[index].attrSet('style', 'font-family: monospace')
  return renderInlineCode(tokens, index, options, env, renderer)
}
parser.renderer.rules.image = () => {
  throw new ExtensionError('invalid_arguments', '分段输入 Markdown 正文，图片请通过已授权的文件工具插入')
}
parser.renderer.rules.link_open = (tokens, index, options, _env, renderer) => {
  const href = tokens[index].attrGet('href') || ''
  const url = URL.canParse(href) ? new URL(href) : undefined
  if (!url || !/^https?:$/.test(url.protocol) || url.username || url.password) {
    throw new ExtensionError('invalid_arguments', '富文本链接仅支持无凭据的 HTTP(S) 地址')
  }
  return renderer.renderToken(tokens, index, options)
}

export function richTextFromMarkdown(text: string) {
  if (!text.trim() || text.length > 8000) throw new ExtensionError('invalid_arguments', 'Markdown 正文长度无效')
  // The final LF is added by the renderer outside of the last block.
  // A DOM paste would insert it as a text node before the editor's own BR.
  return parser.render(text).replace(/\n$/, '')
}
