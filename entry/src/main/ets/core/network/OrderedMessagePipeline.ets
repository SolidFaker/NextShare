export type MessageTask = (epoch: number) => Promise<void>;
export type MessageErrorHandler = (error: Error) => void;

export class OrderedMessagePipeline {
  private chain: Promise<void> = Promise.resolve();
  private epoch = 0;

  get currentEpoch(): number {
    return this.epoch;
  }

  enqueue(task: MessageTask, onError: MessageErrorHandler): void {
    const epoch = this.epoch;
    this.chain = this.chain.then(async () => {
      if (epoch !== this.epoch) {
        return;
      }
      try {
        await task(epoch);
      } catch (error) {
        if (epoch === this.epoch) {
          onError(error as Error);
        }
      }
    });
  }

  invalidate(): void {
    this.epoch++;
  }

  async wait(): Promise<void> {
    await this.chain;
  }
}
