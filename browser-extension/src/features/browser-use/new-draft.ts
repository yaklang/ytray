import { ExtensionError } from '@/shared/errors'

interface Editor {
  node_id: string
  kind: string
  text: string
  empty: boolean
  images: number
  formatting?: Record<string, number>
  heading_levels?: string
  truncated?: boolean
  selection_active?: boolean
  changed_since_input?: boolean
  value_matches_view?: boolean
}

const auxiliary = '辅助输入框不在新稿写入范围内。仅可按当前状态填写 editors 中的字段。请跳过受限字段并报告，不要重试或把内容填入其他字段。'
const checkBody = '尚未确认正文为空，暂不能填写标题。请用 detail=editor 观察正文。若 frames 中有 editable_body，按其 frame_id 观察后再回主文档核对标题。'

function stop(): never {
  throw new ExtensionError('draft_check_required', '仅在独立空白稿上开始。请用 detail=editor 核对标题、正文及图片。已有内容、选区或操作未确认时停止写入，不要重放。')
}

// Lives on one top-level document. A capture can address just one frame,
// so remember blank-body evidence separately from the latest writable nodes.
export class NewDraft {
  private capture?: string
  private fields: Editor[] = []
  private checkedMain = false
  private blankMainTitle = false
  private bodyDocument?: string
  private title?: string
  private started = false
  private bodySeen = false
  private ready = false
  private conflict = false
  private images = 0
  private expectedHeadings = ''
  private readonly expectedMarks = new Map<string, number>()
  private readonly sent = new Set<string>()

  constructor(readonly scope: string) {}

  get hasInput() {
    return this.title !== undefined || this.started
  }

  get readOnlyHint() {
    return this.conflict ? '本页新稿保护已锁定为只读。清除选区、切换焦点或换工具都不能恢复本次写入。保留现状，只读核验后继续其他独立任务。' : undefined
  }

  private requireWritable() {
    if (this.readOnlyHint) throw new ExtensionError('draft_check_required', this.readOnlyHint)
  }

  observe(capture: string, document: string, fields: Editor[], main = true) {
    if (main) {
      this.checkedMain = true
      this.blankMainTitle = fields.some(field => field.kind === 'title' && field.empty)
    }
    this.capture = capture
    this.fields = fields
    const bodies = fields.filter(field => field.kind !== 'title')
    const body = bodies[0]
    if (bodies.length > 1 || fields.length - bodies.length > 1 || fields.some(field => field.truncated || field.changed_since_input ||
      field.selection_active || field.value_matches_view === false ||
      (field.kind === 'title' && (this.title === undefined ? !field.empty : field.text !== this.title)))) {
      this.conflict = true
    }
    if (body) {
      if ((this.bodyDocument && this.bodyDocument !== document) || (!this.started && !body.empty)) this.conflict = true
      this.bodyDocument = document
      if (this.bodySeen && body.empty) this.conflict = true
      if (this.started && !body.empty) this.bodySeen = true
      this.ready = this.started && !body.empty && body.images === this.images
    }
    if (this.conflict) return 'read_only'
    if (!this.checkedMain) return 'check_title'
    return !this.bodyDocument ? 'check_body'
      : !this.started ? 'blank_body' : this.ready ? 'body_present' : 'check_result'
  }

  // Compare the markup sent to the editor with this draft's live body.
  feedback(main: boolean, fillable?: ReadonlySet<string>) {
    if (this.readOnlyHint) return { draft_hint: this.readOnlyHint }
    const result = this.editorFeedback(main)
    // Native editability does not imply permission in the draft workflow.
    const extra = fillable && [...fillable].filter(id => !this.fields.some(field => field.node_id === id))
    if (!extra?.length) return result
    const notice = extra.slice(0, 6).join('、') + ' 等为' + auxiliary
    return { ...result, draft_hint: (result.draft_hint ?? '') + notice }
  }

  // A formatting difference alone does not authorize a second paste.
  private editorFeedback(main: boolean): { draft_hint?: string; missing_formatting?: Record<string, number>; heading_changes?: Record<string, number> } {
    if (main && !this.bodyDocument && this.fields.some(field => field.kind === 'title')) {
      return { draft_hint: checkBody }
    }
    if (main && this.title !== undefined && !this.started && this.bodyDocument
      && this.fields.length === 1 && this.fields[0].kind === 'title') {
      return { draft_hint: '标题已确认。当前快照只含标题，之前的正文快照已失效。请按正文框架的 frame_id 重新读取 detail=editor，使用返回的最新编号。' }
    }
    if (!this.started && this.fields.some(field => field.kind === 'source' && field.empty)) {
      return { draft_hint: '这里是源码输入区，不支持 format=markdown 富文本粘贴。需要本地图片与正文混排时，先核实图片插入能力。若已有可用的富文本编辑器，优先复用。' }
    }
    const body = this.fields.find(field => field.kind === 'body')
    if (!main && body?.empty && this.title === undefined && !this.started) {
      if (this.blankMainTitle) {
        return { draft_hint: '主文档已有独立的空标题，正文也已确认空白。若稿件有标题，请先回到 detail=editor、frame_id=0 填写标题。先写正文可能触发自动命名，外部标题变化会锁定本稿。' }
      }
      if (this.checkedMain) return {}
      return { draft_hint: '当前快照仅能操作此正文框架。若标题在主文档，请先用 detail=editor、frame_id=0 重新观察标题，不能沿用旧快照。' }
    }
    if (body?.empty && this.started) {
      return { draft_hint: '已投递正文，暂未读到结果。仅回读，不能重发。' }
    }
    if (!body?.formatting || body.truncated) return {}
    const missing: Record<string, number> = {}
    for (const [tag, expected] of this.expectedMarks) {
      const difference = expected - (body.formatting[tag] ?? 0)
      if (difference > 0) missing[tag] = difference
    }
    // Only align by position if no headings were inserted or lost.
    const levels = body.heading_levels
    const changes: Record<string, number> = {}
    if (levels && levels.length === this.expectedHeadings.length) {
      for (let i = 0; i < levels.length; i++) {
        if (levels[i] === this.expectedHeadings[i]) continue
        const key = `h${this.expectedHeadings[i]}_to_h${levels[i]}`
        changes[key] = (changes[key] ?? 0) + 1
      }
    }
    const incomplete = Object.keys(missing).length > 0
    const converted = Object.keys(changes).length > 0
    return incomplete || converted ? {
      ...(incomplete ? { missing_formatting: missing } : {}),
      ...(converted ? { heading_changes: changes } : {}),
      draft_hint: '正文回读与已粘贴的格式不一致。核对文字和图片后单独报告格式差异，不要重复粘贴。',
    } : {}
  }

  type(params: Record<string, unknown>) {
    const field = this.fields.find(item => item.node_id === params.node_id)
    this.requireWritable()
    if (!this.checkedMain || this.capture !== params.capture_id || !this.capture) stop()
    if (!field) throw new ExtensionError('draft_check_required', auxiliary)
    if (!this.bodyDocument) throw new ExtensionError('draft_check_required', checkBody)
    const title = field.kind === 'title'
    if (params.mode === 'append') {
      if (!this.ready || title || field.empty) stop()
      if (field.kind === 'body' && typeof params.text === 'string' && /^[\s\u200b]*$/.test(params.text)) {
        throw new ExtensionError('draft_check_required', '未追加空白字符。请用 detail=editor 核对已有分段和图片位置。换行应随正文一起输入，不要单独补写。')
      }
    } else {
      if ((params.mode !== undefined && params.mode !== 'replace') || !field.empty ||
        (title ? this.title !== undefined : this.started)) stop()
      if (!title && this.title && params.format === 'markdown'
        && /^# [ \t]*([^\r\n]+)/.exec(String(params.text))?.[1]?.trim() === this.title.trim()) {
        throw new ExtensionError('draft_check_required', '正文首行和独立标题重复，未粘贴。请核对字段与要输入的内容。')
      }
      params.empty_only = true
    }
    this.capture = undefined
    // Do not adopt a pre-existing body, or a dispatch that returned an error.
    return (markdownHtml?: string) => {
      if (title) this.title = String(params.text)
      else {
        // Only count tags from our HTML-disabled Markdown renderer. Retain
        // counts and levels, never the source text, link targets or rendered HTML.
        if (markdownHtml) {
          for (const [, tag] of markdownHtml.matchAll(/<(h[1-6]|strong|em|a|code|blockquote|ul|ol|li)(?=[ >])/g)) {
            if (tag[0] === 'h' && this.expectedHeadings.length <= 128) this.expectedHeadings += tag[1]
            this.expectedMarks.set(tag, (this.expectedMarks.get(tag) ?? 0) + 1)
          }
        }
        this.started = true
        this.ready = false
      }
    }
  }

  files(params: Record<string, unknown>, fingerprint: string) {
    const ids = params.file_ids
    this.requireWritable()
    if (this.started && !this.ready) {
      throw new ExtensionError('draft_check_required', '本次未投递文件。请先用 detail=editor 回读正文和图片，确认 draft_state=body_present。上次结果不明时不要重发。')
    }
    if (this.ready && this.capture !== params.capture_id) {
      throw new ExtensionError('draft_check_required', '本次尚未投递文件。请用 detail=editor 重新观察上传控件，核对正文后使用该快照。')
    }
    if (!this.ready || !Array.isArray(ids) ||
      ids.length !== 1 || typeof ids[0] !== 'string') stop()
    if (this.sent.has(ids[0]) || this.sent.has(fingerprint)) {
      throw new ExtensionError('draft_check_required', '同一份文件已向本稿发起过投递。本次未重发，请回读图片和位置。')
    }
    // Reserve before dispatch. Even a timed-out response may have caused an upload.
    const id = ids[0]
    this.sent.add(id)
    this.sent.add(fingerprint)
    this.images++
    this.ready = false
    this.capture = undefined
    // Only a definite pre-dispatch rejection can release this reservation.
    // Leave ready and capture invalid until a fresh body observation.
    return (lockDraft = false) => {
      if (lockDraft) this.conflict = true
      this.sent.delete(id)
      this.sent.delete(fingerprint)
      this.images--
    }
  }
}
