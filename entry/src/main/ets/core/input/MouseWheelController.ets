import nativeInput from 'libentry.so';
import { hilog } from '@kit.PerformanceAnalysisKit';
import { BusinessError } from '@kit.BasicServicesKit';

const AXIS_BEGIN = 4;
const AXIS_UPDATE = 5;
const AXIS_END = 6;
const AXIS_INTERVAL_MS = 10;

class MouseWheelController {
  private sendChain: Promise<number> = Promise.resolve(0);
  private activeAxis = false;
  private axisDeltaX = 0;
  private axisDeltaY = 0;

  inject(deltaX: number, deltaY: number): Promise<number> {
    this.sendChain = this.sendChain.then(() => this.injectSequence(deltaX, deltaY))
      .catch((error: BusinessError) => {
        const code = typeof error.code === 'number' ? error.code : 400;
        hilog.error(0x0001, 'NextShare', 'Wheel injection failed: %{public}d %{public}s',
          code, error.message);
        return code;
      });
    return this.sendChain;
  }

  async close(): Promise<void> {
    await this.sendChain;
    if (this.activeAxis) {
      nativeInput.injectMouseWheelPhase(this.axisDeltaX, this.axisDeltaY, AXIS_END);
      this.activeAxis = false;
    }
    this.sendChain = Promise.resolve(0);
  }

  private async injectSequence(deltaX: number, deltaY: number): Promise<number> {
    if (!Number.isFinite(deltaX) || !Number.isFinite(deltaY)) {
      return 400;
    }
    const vertical = Math.abs(deltaY) >= Math.abs(deltaX);
    const delta = vertical ? deltaY : deltaX;
    if (delta === 0) {
      return 0;
    }

    let result: number = nativeInput.injectMouseWheelPhase(deltaX, deltaY, AXIS_BEGIN);
    if (result !== 0) {
      return result;
    }
    this.axisDeltaX = deltaX;
    this.axisDeltaY = deltaY;
    this.activeAxis = true;
    await this.pause();
    result = nativeInput.injectMouseWheelPhase(deltaX, deltaY, AXIS_UPDATE);
    if (result !== 0) {
      return this.endAxis(result);
    }
    await this.pause();
    return this.endAxis(0);
  }

  private endAxis(firstError: number): number {
    const result: number = nativeInput.injectMouseWheelPhase(this.axisDeltaX, this.axisDeltaY, AXIS_END);
    this.activeAxis = false;
    return firstError !== 0 ? firstError : result;
  }

  private async pause(): Promise<void> {
    await new Promise<void>((resolve: () => void) => {
      setTimeout(resolve, AXIS_INTERVAL_MS);
    });
  }
}

export const mouseWheelController = new MouseWheelController();
