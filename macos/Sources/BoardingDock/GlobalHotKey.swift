import Carbon
import Foundation

/// 基于 Carbon RegisterEventHotKey 的全局快捷键（默认 Option + W）：
/// - 兼容 Apple Silicon 与 Intel macOS 13+，无需向用户索取「辅助功能」系统权限
@MainActor
final class GlobalHotKey {
    private static var activeCallback: (@MainActor () -> Void)?
    private static var eventHandlerRef: EventHandlerRef?

    private var hotKeyRef: EventHotKeyRef?

    init(keyCode: UInt32 = UInt32(kVK_ANSI_W), modifiers: UInt32 = UInt32(optionKey), onTrigger: @escaping @MainActor () -> Void) {
        Self.activeCallback = onTrigger
        installHandlerIfNeeded()

        let hotKeyID = EventHotKeyID(signature: OSType(0x42444F43), id: 1) // 'BDOC'
        var ref: EventHotKeyRef?
        let status = RegisterEventHotKey(keyCode, modifiers, hotKeyID, GetApplicationEventTarget(), 0, &ref)
        if status == noErr {
            hotKeyRef = ref
        }
    }

    func unregister() {
        if let ref = hotKeyRef {
            UnregisterEventHotKey(ref)
            hotKeyRef = nil
        }
        Self.activeCallback = nil
    }

    private func installHandlerIfNeeded() {
        guard Self.eventHandlerRef == nil else { return }
        var eventType = EventTypeSpec(
            eventClass: OSType(kEventClassKeyboard),
            eventKind: UInt32(kEventHotKeyPressed)
        )
        let handler: EventHandlerUPP = { _, _, _ in
            DispatchQueue.main.async {
                MainActor.assumeIsolated {
                    GlobalHotKey.activeCallback?()
                }
            }
            return noErr
        }
        var ref: EventHandlerRef?
        if InstallEventHandler(GetApplicationEventTarget(), handler, 1, &eventType, nil, &ref) == noErr {
            Self.eventHandlerRef = ref
        }
    }
}
