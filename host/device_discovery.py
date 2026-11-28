"""Read-only original-DM30 HID interface discovery. No device report or HTTP I/O."""
import os
import re

PATH_PATTERN = re.compile(r"^\\\\\?\\hid#vid_352f&pid_0101&mi_03(?:&|#)", re.I)

def select_device(paths):
    """Filter exact original-DM30 interface03 paths; never choose among two."""
    unique = {}
    for path in paths:
        if type(path) is str and len(path) <= 1024 and "\0" not in path and PATH_PATTERN.match(path):
            unique[path.lower()] = path
    if len(unique) > 1:
        raise ValueError("Several original DM30 interface03 endpoints are present; no device selected")
    return next(iter(unique.values()), None)

def discover_device_paths():
    """SetupDi path enumeration only: no device handles or HID reports."""
    if os.name != "nt":
        raise OSError("DM30 autostart requires Windows")
    import ctypes as c
    from ctypes import wintypes as w

    class GUID(c.Structure):
        _fields_ = [("Data1", w.DWORD), ("Data2", w.WORD), ("Data3", w.WORD), ("Data4", c.c_ubyte * 8)]

    class InterfaceData(c.Structure):
        _fields_ = [("cbSize", w.DWORD), ("guid", GUID), ("flags", w.DWORD), ("reserved", c.c_void_p)]

    hid = c.WinDLL("hid.dll", use_last_error=True)
    setup = c.WinDLL("setupapi.dll", use_last_error=True)
    hid.HidD_GetHidGuid.argtypes = [c.POINTER(GUID)]
    setup.SetupDiGetClassDevsW.argtypes = [c.POINTER(GUID), w.LPCWSTR, w.HWND, w.DWORD]
    setup.SetupDiGetClassDevsW.restype = w.HANDLE
    setup.SetupDiEnumDeviceInterfaces.argtypes = [w.HANDLE, c.c_void_p, c.POINTER(GUID), w.DWORD, c.POINTER(InterfaceData)]
    setup.SetupDiEnumDeviceInterfaces.restype = w.BOOL
    setup.SetupDiGetDeviceInterfaceDetailW.argtypes = [w.HANDLE, c.POINTER(InterfaceData), c.c_void_p, w.DWORD, c.POINTER(w.DWORD), c.c_void_p]
    setup.SetupDiGetDeviceInterfaceDetailW.restype = w.BOOL
    setup.SetupDiDestroyDeviceInfoList.argtypes = [w.HANDLE]
    setup.SetupDiDestroyDeviceInfoList.restype = w.BOOL
    guid = GUID()
    hid.HidD_GetHidGuid(c.byref(guid))
    devices = setup.SetupDiGetClassDevsW(c.byref(guid), None, None, 0x12)
    if devices == c.c_void_p(-1).value:
        raise c.WinError(c.get_last_error())
    paths = []
    try:
        index = 0
        while True:
            interface = InterfaceData()
            interface.cbSize = c.sizeof(interface)
            if not setup.SetupDiEnumDeviceInterfaces(devices, None, c.byref(guid), index, c.byref(interface)):
                error = c.get_last_error()
                if error == 259:
                    break
                raise c.WinError(error)
            index += 1
            required = w.DWORD()
            setup.SetupDiGetDeviceInterfaceDetailW(devices, c.byref(interface), None, 0, c.byref(required), None)
            if not 6 <= required.value <= 65536:
                raise OSError("Invalid SetupDi interface detail size")
            detail = c.create_string_buffer(required.value)
            c.cast(detail, c.POINTER(w.DWORD))[0] = 8 if c.sizeof(c.c_void_p) == 8 else 6
            if not setup.SetupDiGetDeviceInterfaceDetailW(devices, c.byref(interface), detail, required, c.byref(required), None):
                raise c.WinError(c.get_last_error())
            path = c.wstring_at(c.addressof(detail) + 4)
            if PATH_PATTERN.match(path):
                paths.append(path)
    finally:
        setup.SetupDiDestroyDeviceInfoList(devices)
    return paths
