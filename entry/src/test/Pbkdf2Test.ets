import { sha256ForTest } from './Sha256Test';

/**
 * 纯 TS 的 PBKDF2-HMAC-SHA256，只用于本地单测。
 * 目的是在不依赖设备原生密码学能力的前提下，独立复算跨端固定向量，
 * 从而锁定 HarmonyOS 与 Windows 两端的 KDF 参数完全一致。
 */
function hmacSha256ForTest(key: Uint8Array, data: Uint8Array): Uint8Array {
  const innerInput = new Uint8Array(64 + data.length);
  const outerInput = new Uint8Array(64 + 32);
  for (let index = 0; index < 64; index++) {
    const keyByte = index < key.length ? key[index] : 0;
    innerInput[index] = keyByte ^ 0x36;
    outerInput[index] = keyByte ^ 0x5C;
  }
  innerInput.set(data, 64);
  outerInput.set(sha256ForTest(innerInput), 64);
  return sha256ForTest(outerInput);
}

export function pbkdf2ForTest(password: Uint8Array, salt: Uint8Array, iterations: number,
  keySize: number): Uint8Array {
  const blockCount = Math.ceil(keySize / 32);
  const derived = new Uint8Array(blockCount * 32);

  for (let block = 1; block <= blockCount; block++) {
    const saltBlock = new Uint8Array(salt.length + 4);
    saltBlock.set(salt, 0);
    saltBlock[salt.length] = (block >>> 24) & 0xFF;
    saltBlock[salt.length + 1] = (block >>> 16) & 0xFF;
    saltBlock[salt.length + 2] = (block >>> 8) & 0xFF;
    saltBlock[salt.length + 3] = block & 0xFF;

    let current = hmacSha256ForTest(password, saltBlock);
    const accumulated = new Uint8Array(current);
    for (let round = 1; round < iterations; round++) {
      current = hmacSha256ForTest(password, current);
      for (let index = 0; index < accumulated.length; index++) {
        accumulated[index] = accumulated[index] ^ current[index];
      }
    }
    derived.set(accumulated, (block - 1) * 32);
  }

  return derived.slice(0, keySize);
}
