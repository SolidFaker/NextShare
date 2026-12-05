export interface InjectionAuthorizationState {
  result: number;
  status: number;
  callbackStatus: number;
}

export interface KeyInjectionResult {
  downResult: number;
  upResult: number;
}

export interface PointerLocationResult {
  result: number;
  displayId: number;
  x: number;
  y: number;
  pressedKeys: number;
  pressedMouseButtons: number;
}

export const requestInjectionAuthorization: () => number;
export const queryInjectionAuthorization: () => InjectionAuthorizationState;
export const cancelInjectionAuthorization: () => void;
export const injectTestKey: () => KeyInjectionResult;
export const getPointerLocation: () => PointerLocationResult;
export interface DisplayInfoResult {
  result: number;
  width: number;
  height: number;
  densityDpi: number;
}

export const injectTestMouseMove: () => number;
export const getDisplayInfo: () => DisplayInfoResult;
export const injectKey: (keyCode: number, action: number) => number;
export const injectMouseMove: (deltaX: number, deltaY: number) => number;
export const injectMouseNormalized: (xRatio: number, yRatio: number) => number;
export const injectMouseButton: (button: number, action: number) => number;
export const injectMouseWheelPhase: (deltaX: number, deltaY: number, action: number) => number;
export const releaseAllInput: () => number;
