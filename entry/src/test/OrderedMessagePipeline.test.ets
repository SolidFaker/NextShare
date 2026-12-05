import { describe, it, expect } from '@ohos/hypium';
import { OrderedMessagePipeline } from '../main/ets/core/network/OrderedMessagePipeline';

export default function orderedMessagePipelineTest() {
  describe('orderedMessagePipeline', () => {
    it('runsTasksSerially', 0, async () => {
      const pipeline = new OrderedMessagePipeline();
      const events: string[] = [];
      let releaseFirst: () => void = () => {};
      const firstWait = new Promise<void>((resolve: () => void) => {
        releaseFirst = resolve;
      });
      pipeline.enqueue(async () => {
        events.push('start-first');
        await firstWait;
        events.push('end-first');
      }, () => {});
      pipeline.enqueue(async () => {
        events.push('second');
      }, () => {});
      await Promise.resolve();
      expect(events.join(',')).assertEqual('start-first');

      releaseFirst();
      await pipeline.wait();
      expect(events.join(',')).assertEqual('start-first,end-first,second');
    });

    it('skipsQueuedTasksFromAnInvalidatedSession', 0, async () => {
      const pipeline = new OrderedMessagePipeline();
      const events: string[] = [];
      let releaseFirst: () => void = () => {};
      const firstWait = new Promise<void>((resolve: () => void) => {
        releaseFirst = resolve;
      });
      pipeline.enqueue(async () => {
        events.push('first');
        await firstWait;
      }, () => {});
      pipeline.enqueue(async () => {
        events.push('stale');
      }, () => {});
      await Promise.resolve();
      pipeline.invalidate();
      releaseFirst();
      await pipeline.wait();
      expect(events.join(',')).assertEqual('first');

      pipeline.enqueue(async () => {
        events.push('fresh');
      }, () => {});
      await pipeline.wait();
      expect(events.join(',')).assertEqual('first,fresh');
    });

    it('reportsErrorsAndCanInvalidateFollowingTasks', 0, async () => {
      const pipeline = new OrderedMessagePipeline();
      const events: string[] = [];
      pipeline.enqueue(async () => {
        throw new Error('invalid_message');
      }, (error: Error) => {
        events.push(error.message);
        pipeline.invalidate();
      });
      pipeline.enqueue(async () => {
        events.push('unexpected');
      }, () => {});
      await pipeline.wait();
      expect(events.join(',')).assertEqual('invalid_message');
    });
  });
}
