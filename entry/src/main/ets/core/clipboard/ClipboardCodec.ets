import { buffer, util } from '@kit.ArkTS';

export interface ClipboardPayload {
  data: string;
}

export class ClipboardCodec {
  static readonly MAX_UTF8_BYTES: number = 32 * 1024;

  static encode(text: string): ClipboardPayload {
    const bytes = new Uint8Array(buffer.from(text, 'utf-8').buffer);
    if (bytes.length > ClipboardCodec.MAX_UTF8_BYTES) {
      throw new Error('剪贴板文本超过 32 KiB 限制。');
    }
    return { data: new util.Base64Helper().encodeToStringSync(bytes, util.Type.BASIC) };
  }

  static decode(payload: ClipboardPayload): string {
    if (typeof payload.data !== 'string' || payload.data.length % 4 !== 0) {
      throw new Error('剪贴板数据格式无效。');
    }
    const bytes = new util.Base64Helper().decodeSync(payload.data, util.Type.BASIC);
    if (bytes.length > ClipboardCodec.MAX_UTF8_BYTES) {
      throw new Error('剪贴板文本超过 32 KiB 限制。');
    }
    return buffer.from(bytes).toString('utf-8');
  }
}
