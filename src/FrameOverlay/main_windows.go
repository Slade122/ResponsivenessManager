//go:build windows

package main

import (
	"fmt"
	"os"
	"runtime"
	"syscall"
	"unsafe"
)

const (
	windowClassName  = "FrameOverlayWindow"
	windowHeight     = panelTop + panelHeight + 1
	wsPopup          = 0x80000000
	wsExTopmost      = 0x00000008
	wsExTransparent  = 0x00000020
	wsExToolWindow   = 0x00000080
	wsExLayered      = 0x00080000
	wsExNoActivate   = 0x08000000
	lwaColorKey      = 0x00000001
	lwaAlpha         = 0x00000002
	wmDestroy        = 0x0002
	wmPaint          = 0x000F
	wmTimer          = 0x0113
	wmHotkey         = 0x0312
	wmAppSetVisible  = 0x8001
	wmAppQuit        = 0x8002
	smCxScreen       = 0
	swHide           = 0
	swShowNoActivate = 4
	modAlt           = 0x0001
	modControl       = 0x0002
	vkO              = 0x4F
	vkQ              = 0x51
	hotkeyToggle     = 1
	hotkeyQuit       = 2
	refreshMillis    = 250
)

var (
	user32 = syscall.NewLazyDLL("user32.dll")
	gdi32  = syscall.NewLazyDLL("gdi32.dll")
	kernel = syscall.NewLazyDLL("kernel32.dll")

	registerClassEx       = user32.NewProc("RegisterClassExW")
	createWindowEx        = user32.NewProc("CreateWindowExW")
	defWindowProc         = user32.NewProc("DefWindowProcW")
	getSystemMetrics      = user32.NewProc("GetSystemMetrics")
	showWindow            = user32.NewProc("ShowWindow")
	setTimer              = user32.NewProc("SetTimer")
	killTimer             = user32.NewProc("KillTimer")
	destroyWindow         = user32.NewProc("DestroyWindow")
	registerHotKey        = user32.NewProc("RegisterHotKey")
	unregisterHotKey      = user32.NewProc("UnregisterHotKey")
	messageBox            = user32.NewProc("MessageBoxW")
	getMessage            = user32.NewProc("GetMessageW")
	translateMessage      = user32.NewProc("TranslateMessage")
	dispatchMessage       = user32.NewProc("DispatchMessageW")
	postQuitMessage       = user32.NewProc("PostQuitMessage")
	invalidateRect        = user32.NewProc("InvalidateRect")
	setLayeredWindowAttrs = user32.NewProc("SetLayeredWindowAttributes")
	beginPaint            = user32.NewProc("BeginPaint")
	endPaint              = user32.NewProc("EndPaint")
	getClientRect         = user32.NewProc("GetClientRect")
	fillRect              = user32.NewProc("FillRect")

	createSolidBrush = gdi32.NewProc("CreateSolidBrush")
	deleteObject     = gdi32.NewProc("DeleteObject")
	setBkMode        = gdi32.NewProc("SetBkMode")
	setTextColor     = gdi32.NewProc("SetTextColor")
	createFont       = gdi32.NewProc("CreateFontW")
	selectObject     = gdi32.NewProc("SelectObject")
	textOut          = gdi32.NewProc("TextOutW")

	getModuleHandle = kernel.NewProc("GetModuleHandleW")
	windowCallback  = syscall.NewCallback(windowProc)
	state           appState
)

type windowClass struct {
	size        uint32
	style       uint32
	windowProc  uintptr
	classExtra  int32
	windowExtra int32
	instance    uintptr
	icon        uintptr
	cursor      uintptr
	background  uintptr
	menuName    *uint16
	className   *uint16
	smallIcon   uintptr
}

type point struct {
	x int32
	y int32
}

type message struct {
	window  uintptr
	id      uint32
	wParam  uintptr
	lParam  uintptr
	time    uint32
	point   point
	private uint32
}

type rectangle struct {
	left   int32
	top    int32
	right  int32
	bottom int32
}

type paintStruct struct {
	deviceContext uintptr
	erase         int32
	paint         rectangle
	restore       int32
	incUpdate     int32
	reserved      [32]byte
}

type appState struct {
	window   uintptr
	visible  bool
	manager  managerTelemetryState
	model    overlayModel
	renderer overlayRenderer
}

func main() {
	runtime.LockOSThread()
	if err := run(); err != nil {
		text, _ := syscall.UTF16PtrFromString(err.Error())
		title, _ := syscall.UTF16PtrFromString("FrameOverlay")
		messageBox.Call(0, uintptr(unsafe.Pointer(text)), uintptr(unsafe.Pointer(title)), 0x10)
	}
}

func run() error {
	state.visible = !startHidden(os.Args[1:])
	state.manager = newManagerTelemetryState()
	managerClient := newManagerTelemetryClient(&state.manager)
	managerClient.start()
	defer managerClient.close()

	className, _ := syscall.UTF16PtrFromString(windowClassName)
	class := windowClass{
		size:       uint32(unsafe.Sizeof(windowClass{})),
		windowProc: windowCallback,
		instance:   currentModule(),
		className:  className,
	}
	if atom, _, err := registerClassEx.Call(uintptr(unsafe.Pointer(&class))); atom == 0 {
		return fmt.Errorf("RegisterClassExW: %w", err)
	}

	width, _, _ := getSystemMetrics.Call(smCxScreen)
	title, _ := syscall.UTF16PtrFromString("FrameOverlay")
	state.window, _, _ = createWindowEx.Call(
		wsExTopmost|wsExTransparent|wsExToolWindow|wsExLayered|wsExNoActivate,
		uintptr(unsafe.Pointer(className)),
		uintptr(unsafe.Pointer(title)),
		wsPopup,
		0, 0, width, windowHeight,
		0, 0, class.instance, 0,
	)
	if state.window == 0 {
		return fmt.Errorf("CreateWindowExW failed")
	}
	defer destroyOverlay()

	setLayeredWindowAttrs.Call(state.window, transparencyKey, 255, lwaAlpha|lwaColorKey)
	if state.visible {
		showWindow.Call(state.window, swShowNoActivate)
	}
	if timer, _, err := setTimer.Call(state.window, 1, refreshMillis, 0); timer == 0 {
		return fmt.Errorf("SetTimer: %w", err)
	}
	if result, _, err := registerHotKey.Call(state.window, hotkeyToggle, modControl|modAlt, vkO); result == 0 {
		return fmt.Errorf("RegisterHotKey (Ctrl+Alt+O): %w", err)
	}
	if result, _, err := registerHotKey.Call(state.window, hotkeyQuit, modControl|modAlt, vkQ); result == 0 {
		unregisterHotKey.Call(state.window, hotkeyToggle)
		return fmt.Errorf("RegisterHotKey (Ctrl+Alt+Q): %w", err)
	}

	var msg message
	for {
		result, _, _ := getMessage.Call(uintptr(unsafe.Pointer(&msg)), 0, 0, 0)
		if int32(result) <= 0 {
			break
		}
		translateMessage.Call(uintptr(unsafe.Pointer(&msg)))
		dispatchMessage.Call(uintptr(unsafe.Pointer(&msg)))
	}
	return nil
}

func startHidden(arguments []string) bool {
	for _, argument := range arguments {
		if argument == "--hidden" {
			return true
		}
	}
	return false
}

func currentModule() uintptr {
	handle, _, _ := getModuleHandle.Call(0)
	return handle
}

func destroyOverlay() {
	if state.window == 0 {
		return
	}
	destroyWindow.Call(state.window)
	killTimer.Call(state.window, 1)
	unregisterHotKey.Call(state.window, hotkeyToggle)
	unregisterHotKey.Call(state.window, hotkeyQuit)
	state.window = 0
	state.renderer.close()
}

func setOverlayVisible(hwnd uintptr, visible bool) {
	state.visible = visible
	if visible {
		showWindow.Call(hwnd, swShowNoActivate)
	} else {
		showWindow.Call(hwnd, swHide)
	}
}

func windowProc(hwnd uintptr, msg uint32, wParam, lParam uintptr) uintptr {
	switch msg {
	case wmPaint:
		paintOverlay(hwnd)
		return 0
	case wmTimer:
		snapshot, status, available := state.manager.current(managerCurrentUptime())
		if !available {
			state.model.reset()
			state.model.managerStatus = status
		} else {
			state.model.record(snapshot, frameSnapshotFromManager(snapshot), flowSnapshotFromManager(snapshot))
			state.model.managerStatus = ""
		}
		invalidateRect.Call(hwnd, 0, 0)
		return 0
	case wmHotkey:
		switch wParam {
		case hotkeyToggle:
			setOverlayVisible(hwnd, !state.visible)
		case hotkeyQuit:
			destroyWindow.Call(hwnd)
		}
		return 0
	case wmAppSetVisible:
		setOverlayVisible(hwnd, wParam != 0)
		return 0
	case wmAppQuit:
		destroyWindow.Call(hwnd)
		return 0
	case wmDestroy:
		postQuitMessage.Call(0)
		return 0
	default:
		result, _, _ := defWindowProc.Call(hwnd, uintptr(msg), wParam, lParam)
		return result
	}
}
