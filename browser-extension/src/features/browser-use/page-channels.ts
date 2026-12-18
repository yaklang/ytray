// Only the instance owns the physical port. A page can write and close its
// own channel, never enumerate, disconnect or send on a sibling's channel.
export interface PagePort {
  postMessage(message: object): void;
  disconnect(): void;
}

interface Receiver {
  message(input: unknown): void;
  closed(transportLost: boolean, channel: string): void;
}

export class PageChannels {
  private readonly pages = new Map<string, Receiver>();

  constructor(private readonly instance: Pick<PagePort, 'postMessage'>) {}

  open(receiver: Receiver): PagePort {
    const channel = crypto.randomUUID().replaceAll('-', '');
    this.pages.set(channel, receiver);
    return {
      postMessage: (message) => {
        if (this.pages.get(channel) !== receiver) throw new Error('Browser page disconnected');
        const frame = { ...message, channel };
        // A single oversized observation would tear down the entire Windows
        // pipe. Refuse just this reply and keep sibling requests routable.
        if ('result' in message && 'id' in message && typeof message.id === 'string') {
          const json = JSON.stringify(frame);
          if (json.length > 64 * 1024 && new TextEncoder().encode(json).length > 256 * 1024) {
            const observation = message.result && typeof message.result === 'object' && 'nodes' in message.result;
            this.instance.postMessage({
              type: 'response', id: message.id, channel,
              error: observation
                ? { code: 'observation_too_large', message: '观察结果过大，请使用摘要或缩小查询范围' }
                : { code: 'action_unconfirmed', message: '结果过大，请重新观察，不要重复操作' },
            });
            return;
          }
        }
        this.instance.postMessage(frame);
      },
      disconnect: () => {
        if (this.pages.delete(channel)) this.instance.postMessage({ type: 'close', channel });
      },
    };
  }

  receive(input: Record<string, unknown>): void {
    const { channel } = input;
    if (typeof channel !== 'string') return;
    const receiver = this.pages.get(channel);
    if (input.type === 'closed') {
      this.pages.delete(channel);
      receiver?.closed(false, channel);
    } else {
      receiver?.message(input);
    }
  }

  disconnected(): void {
    const pages = [...this.pages];
    this.pages.clear();
    for (const [channel, receiver] of pages) receiver.closed(true, channel);
  }
}
