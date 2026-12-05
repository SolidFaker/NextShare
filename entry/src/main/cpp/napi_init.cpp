#include <atomic>
#include <cmath>
#include <cstdint>
#include <mutex>
#include <unordered_set>
#include <napi/native_api.h>
#include <multimodalinput/oh_input_manager.h>
#include <window_manager/oh_display_manager.h>
#include <hilog/log.h>

namespace {
std::atomic<int32_t> g_callbackStatus{UNAUTHORIZED};
std::mutex g_inputMutex;
std::unordered_set<int32_t> g_pressedKeys;
std::unordered_set<int32_t> g_pressedMouseButtons;
int32_t g_displayId = -1;
double g_pointerX = 0;
double g_pointerY = 0;
bool g_pointerValid = false;
constexpr double WHEEL_PIXELS_PER_NOTCH = 45.0;

void OnInjectionAuthorization(Input_InjectionStatus status)
{
    g_callbackStatus.store(static_cast<int32_t>(status));
}

napi_value CreateInt32(napi_env env, int32_t value)
{
    napi_value result = nullptr;
    napi_create_int32(env, value, &result);
    return result;
}

napi_value CreateDouble(napi_env env, double value)
{
    napi_value result = nullptr;
    napi_create_double(env, value, &result);
    return result;
}

void LogMouseError(const char *operation, int32_t result, int32_t action, int32_t button, double x, double y)
{
    if (result == INPUT_SUCCESS) {
        return;
    }
    OH_LOG_Print(LOG_APP, LOG_ERROR, 0x0001, "NextShare",
        "Mouse injection failed: %{public}s result=%{public}d action=%{public}d button=%{public}d " \
        "display=%{public}d x=%{public}d y=%{public}d",
        operation, result, action, button, g_displayId, static_cast<int32_t>(std::lround(x)),
        static_cast<int32_t>(std::lround(y)));
}

void SetProperty(napi_env env, napi_value object, const char *name, napi_value value)
{
    napi_set_named_property(env, object, name, value);
}

bool ReadTwoNumbers(napi_env env, napi_callback_info info, double *first, double *second)
{
    size_t argc = 2;
    napi_value args[2] = {nullptr, nullptr};
    if (napi_get_cb_info(env, info, &argc, args, nullptr, nullptr) != napi_ok || argc < 2) {
        return false;
    }
    return napi_get_value_double(env, args[0], first) == napi_ok &&
        napi_get_value_double(env, args[1], second) == napi_ok;
}

int32_t QueryPointer()
{
    double x = 0;
    double y = 0;
    int32_t displayId = -1;
    int32_t result = OH_Input_GetPointerLocation(&displayId, &x, &y);
    if (result != INPUT_SUCCESS) {
        OH_LOG_Print(LOG_APP, LOG_ERROR, 0x0001, "NextShare",
            "Pointer query failed: %{public}d", result);
    }
    if (result == INPUT_SUCCESS) {
        g_displayId = displayId;
        g_pointerX = x;
        g_pointerY = y;
        g_pointerValid = true;
    }
    return result;
}

void ClampPointerToDisplay(double &x, double &y)
{
    x = std::max(0.0, x);
    y = std::max(0.0, y);
    int32_t width = 0;
    int32_t height = 0;
    if (OH_NativeDisplayManager_GetDefaultDisplayWidth(&width) == DISPLAY_MANAGER_OK && width > 0) {
        x = std::min(x, static_cast<double>(width - 1));
    }
    if (OH_NativeDisplayManager_GetDefaultDisplayHeight(&height) == DISPLAY_MANAGER_OK && height > 0) {
        y = std::min(y, static_cast<double>(height - 1));
    }
}

int32_t EnsurePointer()
{
    if (g_pointerValid) {
        ClampPointerToDisplay(g_pointerX, g_pointerY);
        return INPUT_SUCCESS;
    }
    return QueryPointer();
}

int32_t InjectKeyCode(int32_t keyCode, int32_t action)
{
    if (action != KEY_ACTION_DOWN && action != KEY_ACTION_UP) {
        return INPUT_PARAMETER_ERROR;
    }

    Input_KeyEvent *event = OH_Input_CreateKeyEvent();
    if (event == nullptr) {
        return INPUT_PARAMETER_ERROR;
    }

    OH_Input_SetKeyEventKeyCode(event, keyCode);
    OH_Input_SetKeyEventAction(event, action);
    int32_t result = OH_Input_InjectKeyEvent(event);
    OH_Input_DestroyKeyEvent(&event);
    if (result == INPUT_SUCCESS) {
        if (action == KEY_ACTION_DOWN) {
            g_pressedKeys.insert(keyCode);
        } else {
            g_pressedKeys.erase(keyCode);
        }
    }
    return result;
}

int32_t InjectMouseDelta(double deltaX, double deltaY)
{
    int32_t result = EnsurePointer();
    if (result != INPUT_SUCCESS) {
        return result;
    }

    double targetX = g_pointerX + deltaX;
    double targetY = g_pointerY + deltaY;
    ClampPointerToDisplay(targetX, targetY);
    Input_MouseEvent *event = OH_Input_CreateMouseEvent();
    if (event == nullptr) {
        return INPUT_PARAMETER_ERROR;
    }

    OH_Input_SetMouseEventAction(event, MOUSE_ACTION_MOVE);
    if (g_pressedMouseButtons.empty()) {
        OH_Input_SetMouseEventButton(event, MOUSE_BUTTON_NONE);
    } else {
        OH_Input_SetMouseEventButton(event, *g_pressedMouseButtons.begin());
    }
    OH_Input_SetMouseEventDisplayId(event, g_displayId);
    OH_Input_SetMouseEventDisplayX(event, static_cast<int32_t>(std::lround(targetX)));
    OH_Input_SetMouseEventDisplayY(event, static_cast<int32_t>(std::lround(targetY)));
    OH_Input_SetMouseEventGlobalX(event, static_cast<int32_t>(std::lround(targetX)));
    OH_Input_SetMouseEventGlobalY(event, static_cast<int32_t>(std::lround(targetY)));
    result = OH_Input_InjectMouseEventGlobal(event);
    LogMouseError("move", result, MOUSE_ACTION_MOVE, MOUSE_BUTTON_NONE, targetX, targetY);
    OH_Input_DestroyMouseEvent(&event);
    if (result == INPUT_SUCCESS) {
        g_pointerX = targetX;
        g_pointerY = targetY;
    }
    return result;
}

int32_t InjectMouseNormalized(double xRatio, double yRatio)
{
    if (!std::isfinite(xRatio) || !std::isfinite(yRatio)) {
        return INPUT_PARAMETER_ERROR;
    }

    int32_t width = 0;
    int32_t height = 0;
    int32_t widthResult = OH_NativeDisplayManager_GetDefaultDisplayWidth(&width);
    int32_t heightResult = OH_NativeDisplayManager_GetDefaultDisplayHeight(&height);
    if (widthResult != DISPLAY_MANAGER_OK || heightResult != DISPLAY_MANAGER_OK || width <= 0 || height <= 0) {
        OH_LOG_Print(LOG_APP, LOG_ERROR, 0x0001, "NextShare",
            "Display metrics failed: widthResult=%{public}d heightResult=%{public}d width=%{public}d height=%{public}d",
            widthResult, heightResult, width, height);
        return INPUT_PARAMETER_ERROR;
    }

    uint64_t displayId = 0;
    int32_t displayIdResult = OH_NativeDisplayManager_GetDefaultDisplayId(&displayId);
    if (displayIdResult != DISPLAY_MANAGER_OK) {
        OH_LOG_Print(LOG_APP, LOG_ERROR, 0x0001, "NextShare",
            "Default display ID failed: %{public}d", displayIdResult);
        return INPUT_PARAMETER_ERROR;
    }

    double clampedX = std::max(0.0, std::min(1.0, xRatio));
    double clampedY = std::max(0.0, std::min(1.0, yRatio));
    g_displayId = static_cast<int32_t>(displayId);
    g_pointerX = clampedX * (width - 1);
    g_pointerY = clampedY * (height - 1);
    g_pointerValid = true;
    return InjectMouseDelta(0, 0);
}

int32_t InjectMouseButtonCode(int32_t button, int32_t action)
{
    if (action != MOUSE_ACTION_BUTTON_DOWN && action != MOUSE_ACTION_BUTTON_UP) {
        return INPUT_PARAMETER_ERROR;
    }

    int32_t result = EnsurePointer();
    if (result != INPUT_SUCCESS) {
        return result;
    }

    Input_MouseEvent *event = OH_Input_CreateMouseEvent();
    if (event == nullptr) {
        return INPUT_PARAMETER_ERROR;
    }

    OH_Input_SetMouseEventAction(event, action);
    OH_Input_SetMouseEventButton(event, button);
    OH_Input_SetMouseEventDisplayId(event, g_displayId);
    OH_Input_SetMouseEventDisplayX(event, static_cast<int32_t>(std::lround(g_pointerX)));
    OH_Input_SetMouseEventDisplayY(event, static_cast<int32_t>(std::lround(g_pointerY)));
    OH_Input_SetMouseEventGlobalX(event, static_cast<int32_t>(std::lround(g_pointerX)));
    OH_Input_SetMouseEventGlobalY(event, static_cast<int32_t>(std::lround(g_pointerY)));
    result = OH_Input_InjectMouseEventGlobal(event);
    LogMouseError("button", result, action, button, g_pointerX, g_pointerY);
    OH_Input_DestroyMouseEvent(&event);
    if (result == INPUT_SUCCESS) {
        if (action == MOUSE_ACTION_BUTTON_DOWN) {
            g_pressedMouseButtons.insert(button);
        } else {
            g_pressedMouseButtons.erase(button);
        }
    }
    return result;
}

int32_t MapProtocolMouseButton(double protocolButton)
{
    switch (static_cast<int32_t>(protocolButton)) {
        case 1: return MOUSE_BUTTON_LEFT;
        case 2: return MOUSE_BUTTON_RIGHT;
        case 3: return MOUSE_BUTTON_MIDDLE;
        case 4: return MOUSE_BUTTON_BACK;
        case 5: return MOUSE_BUTTON_FORWARD;
        default: return INPUT_PARAMETER_ERROR;
    }
}

int32_t InjectMouseAxisPhase(double deltaX, double deltaY, int32_t action)
{
    if (!std::isfinite(deltaX) || !std::isfinite(deltaY) ||
        (action != MOUSE_ACTION_AXIS_BEGIN && action != MOUSE_ACTION_AXIS_UPDATE &&
        action != MOUSE_ACTION_AXIS_END)) {
        return INPUT_PARAMETER_ERROR;
    }

    int32_t result = EnsurePointer();
    if (result != INPUT_SUCCESS) {
        return result;
    }

    bool vertical = std::fabs(deltaY) >= std::fabs(deltaX);
    double delta = vertical ? -deltaY : deltaX;
    if (delta == 0) {
        return INPUT_SUCCESS;
    }

    Input_MouseEvent *event = OH_Input_CreateMouseEvent();
    if (event == nullptr) {
        return INPUT_PARAMETER_ERROR;
    }

    OH_Input_SetMouseEventAction(event, action);
    OH_Input_SetMouseEventButton(event, MOUSE_BUTTON_NONE);
    OH_Input_SetMouseEventDisplayId(event, g_displayId);
    OH_Input_SetMouseEventDisplayX(event, static_cast<int32_t>(std::lround(g_pointerX)));
    OH_Input_SetMouseEventDisplayY(event, static_cast<int32_t>(std::lround(g_pointerY)));
    OH_Input_SetMouseEventAxisType(event, vertical ? MOUSE_AXIS_SCROLL_VERTICAL : MOUSE_AXIS_SCROLL_HORIZONTAL);
    OH_Input_SetMouseEventAxisValue(event,
        action == MOUSE_ACTION_AXIS_UPDATE ?
        static_cast<float>(delta / 120.0 * WHEEL_PIXELS_PER_NOTCH) : 0.0f);
    OH_Input_SetMouseEventGlobalX(event, static_cast<int32_t>(std::lround(g_pointerX)));
    OH_Input_SetMouseEventGlobalY(event, static_cast<int32_t>(std::lround(g_pointerY)));
    result = OH_Input_InjectMouseEventGlobal(event);
    OH_LOG_Print(LOG_APP, LOG_INFO, 0x0001, "NextShare",
        "Wheel phase: action=%{public}d axis=%{public}d value=%{public}.3f result=%{public}d",
        action, vertical ? MOUSE_AXIS_SCROLL_VERTICAL : MOUSE_AXIS_SCROLL_HORIZONTAL,
        OH_Input_GetMouseEventAxisValue(event), result);
    LogMouseError("axis", result, action, MOUSE_BUTTON_NONE, g_pointerX, g_pointerY);
    OH_Input_DestroyMouseEvent(&event);
    return result;
}

int32_t ReleaseAllInput()
{
    int32_t firstError = INPUT_SUCCESS;
    const auto pressedKeys = g_pressedKeys;
    const auto pressedMouseButtons = g_pressedMouseButtons;
    for (int32_t keyCode : pressedKeys) {
        int32_t result = InjectKeyCode(keyCode, KEY_ACTION_UP);
        if (result != INPUT_SUCCESS && firstError == INPUT_SUCCESS) {
            firstError = result;
        }
    }
    for (int32_t button : pressedMouseButtons) {
        int32_t result = InjectMouseButtonCode(button, MOUSE_ACTION_BUTTON_UP);
        if (result != INPUT_SUCCESS && firstError == INPUT_SUCCESS) {
            firstError = result;
        }
    }
    g_pressedKeys.clear();
    g_pressedMouseButtons.clear();
    return firstError;
}

napi_value RequestInjectionAuthorization(napi_env env, napi_callback_info info)
{
    int32_t result = OH_Input_RequestInjection(OnInjectionAuthorization);
    return CreateInt32(env, result);
}

napi_value QueryInjectionAuthorization(napi_env env, napi_callback_info info)
{
    Input_InjectionStatus status = UNAUTHORIZED;
    int32_t result = OH_Input_QueryAuthorizedStatus(&status);

    napi_value object = nullptr;
    napi_create_object(env, &object);
    SetProperty(env, object, "result", CreateInt32(env, result));
    SetProperty(env, object, "status", CreateInt32(env, static_cast<int32_t>(status)));
    SetProperty(env, object, "callbackStatus", CreateInt32(env, g_callbackStatus.load()));
    return object;
}

napi_value CancelInjectionAuthorization(napi_env env, napi_callback_info info)
{
    std::lock_guard<std::mutex> lock(g_inputMutex);
    ReleaseAllInput();
    OH_Input_CancelInjection();
    g_callbackStatus.store(UNAUTHORIZED);

    napi_value result = nullptr;
    napi_get_undefined(env, &result);
    return result;
}

napi_value CreateKeyInjectionResult(napi_env env, int32_t downResult, int32_t upResult)
{
    napi_value object = nullptr;
    napi_create_object(env, &object);
    SetProperty(env, object, "downResult", CreateInt32(env, downResult));
    SetProperty(env, object, "upResult", CreateInt32(env, upResult));
    return object;
}

napi_value InjectTestKey(napi_env env, napi_callback_info info)
{
    std::lock_guard<std::mutex> lock(g_inputMutex);
    int32_t downResult = InjectKeyCode(KEYCODE_A, KEY_ACTION_DOWN);
    int32_t upResult = InjectKeyCode(KEYCODE_A, KEY_ACTION_UP);
    return CreateKeyInjectionResult(env, downResult, upResult);
}

napi_value GetPointerLocation(napi_env env, napi_callback_info info)
{
    std::lock_guard<std::mutex> lock(g_inputMutex);
    int32_t result = QueryPointer();

    napi_value object = nullptr;
    napi_create_object(env, &object);
    SetProperty(env, object, "result", CreateInt32(env, result));
    SetProperty(env, object, "displayId", CreateInt32(env, g_displayId));
    SetProperty(env, object, "x", CreateDouble(env, g_pointerX));
    SetProperty(env, object, "y", CreateDouble(env, g_pointerY));
    SetProperty(env, object, "pressedKeys", CreateInt32(env, static_cast<int32_t>(g_pressedKeys.size())));
    SetProperty(env, object, "pressedMouseButtons",
        CreateInt32(env, static_cast<int32_t>(g_pressedMouseButtons.size())));
    return object;
}

napi_value GetDisplayInfo(napi_env env, napi_callback_info info)
{
    int32_t width = 0;
    int32_t height = 0;
    int32_t densityDpi = 0;
    int32_t widthResult = OH_NativeDisplayManager_GetDefaultDisplayWidth(&width);
    int32_t heightResult = OH_NativeDisplayManager_GetDefaultDisplayHeight(&height);
    int32_t densityResult = OH_NativeDisplayManager_GetDefaultDisplayDensityDpi(&densityDpi);
    int32_t result = widthResult == DISPLAY_MANAGER_OK && heightResult == DISPLAY_MANAGER_OK &&
        densityResult == DISPLAY_MANAGER_OK ? INPUT_SUCCESS : INPUT_PARAMETER_ERROR;

    napi_value object = nullptr;
    napi_create_object(env, &object);
    SetProperty(env, object, "result", CreateInt32(env, result));
    SetProperty(env, object, "width", CreateInt32(env, width));
    SetProperty(env, object, "height", CreateInt32(env, height));
    SetProperty(env, object, "densityDpi", CreateInt32(env, densityDpi));
    return object;
}

napi_value InjectTestMouseMove(napi_env env, napi_callback_info info)
{
    std::lock_guard<std::mutex> lock(g_inputMutex);
    int32_t result = InjectMouseDelta(20, 0);
    return CreateInt32(env, result);
}

// HID usage（页 0x07）→ 鸿蒙 KeyCode。
// 注入接口要的是鸿蒙 KeyCode（2000 起），而 Windows 端发的是 HID usage，
// 直接把 HID 数值塞进去只会注入到完全无关的键上——这也是小键盘失效的原因。
constexpr int32_t HidToKeyCode(uint16_t usage)
{
    // 字母 A-Z：0x04..0x1D
    if (usage >= 0x04 && usage <= 0x1D) {
        return KEYCODE_A + (usage - 0x04);
    }
    // 数字 1-9：0x1E..0x26，0：0x27
    if (usage >= 0x1E && usage <= 0x26) {
        return KEYCODE_1 + (usage - 0x1E);
    }
    switch (usage) {
        case 0x27: return KEYCODE_0;
        case 0x28: return KEYCODE_ENTER;
        case 0x29: return KEYCODE_ESCAPE;
        case 0x2A: return KEYCODE_DEL;
        case 0x2B: return KEYCODE_TAB;
        case 0x2C: return KEYCODE_SPACE;
        case 0x2D: return KEYCODE_MINUS;
        case 0x2E: return KEYCODE_EQUALS;
        case 0x2F: return KEYCODE_LEFT_BRACKET;
        case 0x30: return KEYCODE_RIGHT_BRACKET;
        case 0x31: return KEYCODE_BACKSLASH;
        case 0x33: return KEYCODE_SEMICOLON;
        case 0x34: return KEYCODE_APOSTROPHE;
        case 0x35: return KEYCODE_GRAVE;
        case 0x36: return KEYCODE_COMMA;
        case 0x37: return KEYCODE_PERIOD;
        case 0x38: return KEYCODE_SLASH;
        case 0x39: return KEYCODE_CAPS_LOCK;
        case 0x46: return KEYCODE_SYSRQ;
        case 0x47: return KEYCODE_SCROLL_LOCK;
        case 0x48: return KEYCODE_BREAK;
        case 0x49: return KEYCODE_INSERT;
        case 0x4A: return KEYCODE_MOVE_HOME;
        case 0x4B: return KEYCODE_PAGE_UP;
        case 0x4C: return KEYCODE_FORWARD_DEL;
        case 0x4D: return KEYCODE_MOVE_END;
        case 0x4E: return KEYCODE_PAGE_DOWN;
        case 0x4F: return KEYCODE_DPAD_RIGHT;
        case 0x50: return KEYCODE_DPAD_LEFT;
        case 0x51: return KEYCODE_DPAD_DOWN;
        case 0x52: return KEYCODE_DPAD_UP;
        case 0x53: return KEYCODE_NUM_LOCK;
        // 小键盘：数字映射到主键区数字。
        // 鸿蒙的 KEYCODE_NUMPAD_* 需要系统侧 NumLock 状态配合，注入时无人设置，
        // 结果常被当成导航键；映射到主键区数字才能稳定输入数字。
        case 0x54: return KEYCODE_SLASH;
        case 0x55: return KEYCODE_STAR;
        case 0x56: return KEYCODE_MINUS;
        case 0x57: return KEYCODE_PLUS;
        case 0x58: return KEYCODE_ENTER;
        case 0x59: return KEYCODE_1;
        case 0x5A: return KEYCODE_2;
        case 0x5B: return KEYCODE_3;
        case 0x5C: return KEYCODE_4;
        case 0x5D: return KEYCODE_5;
        case 0x5E: return KEYCODE_6;
        case 0x5F: return KEYCODE_7;
        case 0x60: return KEYCODE_8;
        case 0x61: return KEYCODE_9;
        case 0x62: return KEYCODE_0;
        case 0x63: return KEYCODE_PERIOD;
        case 0x65: return KEYCODE_MENU;
        // 修饰键
        case 0xE0: return KEYCODE_CTRL_LEFT;
        case 0xE1: return KEYCODE_SHIFT_LEFT;
        case 0xE2: return KEYCODE_ALT_LEFT;
        case 0xE3: return KEYCODE_META_LEFT;
        case 0xE4: return KEYCODE_CTRL_RIGHT;
        case 0xE5: return KEYCODE_SHIFT_RIGHT;
        case 0xE6: return KEYCODE_ALT_RIGHT;
        case 0xE7: return KEYCODE_META_RIGHT;
        default: return 0;
    }
}

napi_value InjectKey(napi_env env, napi_callback_info info)
{
    double keyCode = 0;
    double action = 0;
    if (!ReadTwoNumbers(env, info, &keyCode, &action)) {
        return CreateInt32(env, INPUT_PARAMETER_ERROR);
    }

    // 0x04~0xE7 一并给出字母/数字区间：F1-F12 单独判。
    uint16_t usage = static_cast<uint16_t>(keyCode);
    int32_t mapped = HidToKeyCode(usage);
    if (mapped == 0 && usage >= 0x3A && usage <= 0x45) {
        mapped = KEYCODE_F1 + (usage - 0x3A);
    }
    if (mapped == 0) {
        // 未收录的按键明确返回参数错误，交给上层提示，而不是注入到错误的键上。
        return CreateInt32(env, INPUT_PARAMETER_ERROR);
    }

    std::lock_guard<std::mutex> lock(g_inputMutex);
    int32_t result = InjectKeyCode(mapped, static_cast<int32_t>(action));
    return CreateInt32(env, result);
}

napi_value InjectMouseMove(napi_env env, napi_callback_info info)
{
    double deltaX = 0;
    double deltaY = 0;
    if (!ReadTwoNumbers(env, info, &deltaX, &deltaY)) {
        return CreateInt32(env, INPUT_PARAMETER_ERROR);
    }

    std::lock_guard<std::mutex> lock(g_inputMutex);
    int32_t result = InjectMouseDelta(deltaX, deltaY);
    return CreateInt32(env, result);
}

napi_value InjectMouseNormalized(napi_env env, napi_callback_info info)
{
    double xRatio = 0;
    double yRatio = 0;
    if (!ReadTwoNumbers(env, info, &xRatio, &yRatio)) {
        return CreateInt32(env, INPUT_PARAMETER_ERROR);
    }

    std::lock_guard<std::mutex> lock(g_inputMutex);
    int32_t result = InjectMouseNormalized(xRatio, yRatio);
    return CreateInt32(env, result);
}

napi_value InjectMouseButton(napi_env env, napi_callback_info info)
{
    double protocolButton = 0;
    double protocolAction = 0;
    if (!ReadTwoNumbers(env, info, &protocolButton, &protocolAction)) {
        return CreateInt32(env, INPUT_PARAMETER_ERROR);
    }

    int32_t button = MapProtocolMouseButton(protocolButton);
    if (button == INPUT_PARAMETER_ERROR) {
        return CreateInt32(env, INPUT_PARAMETER_ERROR);
    }

    int32_t action = static_cast<int32_t>(protocolAction);
    if (action == 1) {
        action = MOUSE_ACTION_BUTTON_DOWN;
    } else if (action == 2) {
        action = MOUSE_ACTION_BUTTON_UP;
    } else {
        return CreateInt32(env, INPUT_PARAMETER_ERROR);
    }

    std::lock_guard<std::mutex> lock(g_inputMutex);
    int32_t result = InjectMouseButtonCode(button, action);
    return CreateInt32(env, result);
}

napi_value InjectMouseWheel(napi_env env, napi_callback_info info)
{
    size_t argc = 3;
    napi_value args[3] = {nullptr, nullptr, nullptr};
    double deltaX = 0;
    double deltaY = 0;
    double action = 0;
    if (napi_get_cb_info(env, info, &argc, args, nullptr, nullptr) != napi_ok || argc < 3 ||
        napi_get_value_double(env, args[0], &deltaX) != napi_ok ||
        napi_get_value_double(env, args[1], &deltaY) != napi_ok ||
        napi_get_value_double(env, args[2], &action) != napi_ok) {
        return CreateInt32(env, INPUT_PARAMETER_ERROR);
    }

    std::lock_guard<std::mutex> lock(g_inputMutex);
    int32_t result = InjectMouseAxisPhase(deltaX, deltaY, static_cast<int32_t>(action));
    return CreateInt32(env, result);
}

napi_value ReleaseAll(napi_env env, napi_callback_info info)
{
    std::lock_guard<std::mutex> lock(g_inputMutex);
    int32_t result = ReleaseAllInput();
    return CreateInt32(env, result);
}

static napi_value Init(napi_env env, napi_value exports)
{
    napi_property_descriptor descriptors[] = {
        {"requestInjectionAuthorization", nullptr, RequestInjectionAuthorization, nullptr, nullptr, nullptr,
            napi_default, nullptr},
        {"queryInjectionAuthorization", nullptr, QueryInjectionAuthorization, nullptr, nullptr, nullptr,
            napi_default, nullptr},
        {"cancelInjectionAuthorization", nullptr, CancelInjectionAuthorization, nullptr, nullptr, nullptr,
            napi_default, nullptr},
        {"injectTestKey", nullptr, InjectTestKey, nullptr, nullptr, nullptr, napi_default, nullptr},
        {"getPointerLocation", nullptr, GetPointerLocation, nullptr, nullptr, nullptr, napi_default, nullptr},
        {"getDisplayInfo", nullptr, GetDisplayInfo, nullptr, nullptr, nullptr, napi_default, nullptr},
        {"injectTestMouseMove", nullptr, InjectTestMouseMove, nullptr, nullptr, nullptr, napi_default, nullptr},
        {"injectKey", nullptr, InjectKey, nullptr, nullptr, nullptr, napi_default, nullptr},
        {"injectMouseMove", nullptr, InjectMouseMove, nullptr, nullptr, nullptr, napi_default, nullptr},
        {"injectMouseNormalized", nullptr, InjectMouseNormalized, nullptr, nullptr, nullptr, napi_default, nullptr},
        {"injectMouseButton", nullptr, InjectMouseButton, nullptr, nullptr, nullptr, napi_default, nullptr},
        {"injectMouseWheelPhase", nullptr, InjectMouseWheel, nullptr, nullptr, nullptr, napi_default, nullptr},
        {"releaseAllInput", nullptr, ReleaseAll, nullptr, nullptr, nullptr, napi_default, nullptr},
    };
    napi_define_properties(env, exports, sizeof(descriptors) / sizeof(descriptors[0]), descriptors);
    OH_LOG_Print(LOG_APP, LOG_INFO, 0x0001, "NextShare", "Native input module initialized");
    return exports;
}

napi_module g_inputModule = {
    .nm_version = 1,
    .nm_flags = 0,
    .nm_filename = nullptr,
    .nm_register_func = Init,
    .nm_modname = "entry",
    .nm_priv = nullptr,
    .reserved = {0},
};
}

extern "C" __attribute__((constructor)) void RegisterNextShareInputModule()
{
    napi_module_register(&g_inputModule);
}
