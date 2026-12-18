import { describe, expect, it, vi } from 'vitest';
import { PageChannels } from './page-channels';

describe('native page channels', () => {
  function setup() {
    const postMessage = vi.fn();
    const channels = new PageChannels({ postMessage });
    const page = () => {
      const receiver = { message: vi.fn(), closed: vi.fn() };
      const port = channels.open(receiver);
      port.postMessage({ type: 'share' });
      const channel = postMessage.mock.lastCall![0].channel;
      return { port, receiver, channel };
    };
    return { channels, postMessage, a: page(), b: page() };
  }

  it('routes cancellations and ignores late frames from a revoked page', () => {
    const { channels, postMessage, a, b } = setup();
    expect(a.channel).not.toBe(b.channel);
    channels.receive({ type: 'cancel_observation', channel: b.channel, id: 'same' });
    expect(a.receiver.message).not.toHaveBeenCalled();
    expect(b.receiver.message).toHaveBeenCalledOnce();
    a.port.disconnect();
    a.port.disconnect();
    expect(postMessage).toHaveBeenCalledTimes(3);
    expect(postMessage).toHaveBeenLastCalledWith({ type: 'close', channel: a.channel });
    channels.receive({ type: 'request', channel: a.channel });
    channels.receive({ type: 'request' });
    expect(a.receiver.message).not.toHaveBeenCalled();
    expect(() => a.port.postMessage({ type: 'response' })).toThrow();
    channels.disconnected();
    channels.disconnected();
    expect(a.receiver.closed).not.toHaveBeenCalled();
    expect(b.receiver.closed).toHaveBeenCalledExactlyOnceWith(true, b.channel);
  });

  it('distinguishes a single host timeout from losing the physical connection', () => {
    const { channels, a, b } = setup();
    channels.receive({ type: 'closed', channel: a.channel });
    channels.disconnected();
    expect(a.receiver.closed).toHaveBeenCalledExactlyOnceWith(false, a.channel);
    expect(b.receiver.closed).toHaveBeenCalledExactlyOnceWith(true, b.channel);
  });

  it('keeps an oversized UTF-8 reply local to one page', () => {
    const { postMessage, a, b } = setup();
    a.port.postMessage({ type: 'response', id: 'large', result: { nodes: [{ label: '长'.repeat(90_000) }] } });
    expect(postMessage).toHaveBeenLastCalledWith({
      type: 'response', channel: a.channel, id: 'large', error: expect.objectContaining({ code: 'observation_too_large' }),
    });
    b.port.postMessage({ type: 'response', id: 'other', result: { nodes: [] } });
    expect(postMessage).toHaveBeenLastCalledWith({ type: 'response', channel: b.channel, id: 'other', result: { nodes: [] } });
  });
});
