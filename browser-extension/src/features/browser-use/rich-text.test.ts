import { expect, it } from 'vitest'
import { richTextFromMarkdown } from './rich-text'

it('does not paste a trailing whitespace node or trim code content', () => {
  expect(richTextFromMarkdown('首段\n\n')).toBe('<p>首段</p>')
  expect(richTextFromMarkdown('```\n  x\n\n```')).toBe('<pre><code>  x\n\n</code></pre>')
})

it('retains article structure without accepting raw HTML or fetching images', () => {
  const html = richTextFromMarkdown('## 标题\n\n> **引用**\n\n- `代码`\n- [正文](https://example.net/)\n\n<div>文字</div>')
  for (const tag of ['<h2>标题</h2>', '<blockquote>', '<strong>引用</strong>', '<ul>', '<code style="font-family: monospace">代码</code>', '<a href="https://example.net/">正文</a>', '&lt;div&gt;']) {
    expect(html).toContain(tag)
  }
  for (const text of ['![图片](images/01.png)', '![remote](https://example.org/a.png)', '[链接](./local)', '[链接](https://name@example.org/)']) {
    expect(() => richTextFromMarkdown(text)).toThrow()
  }
  expect(richTextFromMarkdown('[链接](javascript:alert(1))')).not.toContain('<a ')
})
