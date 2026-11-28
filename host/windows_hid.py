"""Deferred Windows HID adapter. Importing this module never opens a device.

The offline installer release does not qualify or enable this adapter for live
installation. It is prepared for a later, explicitly authorized stock test.
"""
import re


class HidError(RuntimeError):
    pass


class WindowsHidTransport:
    def __init__(self, device_path: str, *, allow_system_shared_access=False):
        if type(allow_system_shared_access) is not bool:
            raise HidError("System shared access must be an explicit boolean")
        self.path = device_path
        self.allow_system_shared_access = allow_system_shared_access
        self.handle = None
        self.event = None
        self._k = None
        self._session_mutex = None

    def open(self):
        # Validation before loading APIs, and before any handle or USB request.
        if not self.path.lower().startswith("\\\\?\\hid#") or not re.search(r"hid#vid_352f&pid_0101&mi_03(?:&|#)", self.path, re.I):
            raise HidError("Only the original DM30 VID352F/PID0101 interface03 is accepted")
        import os
        if os.name != "nt":
            raise HidError("Windows HID adapter is unavailable on this platform")
        import ctypes as c
        from ctypes import wintypes as w
        self.c = c
        self.w = w

        class Overlapped(c.Structure):
            _fields_ = [("Internal", c.c_size_t), ("InternalHigh", c.c_size_t),
                        ("Offset", w.DWORD), ("OffsetHigh", w.DWORD), ("hEvent", w.HANDLE)]

        class Attributes(c.Structure):
            _fields_ = [("Size", w.DWORD), ("VendorID", w.USHORT),
                        ("ProductID", w.USHORT), ("VersionNumber", w.USHORT)]

        class Caps(c.Structure):
            _fields_ = [(name, w.USHORT) for name in
                        ("Usage", "UsagePage", "InputReportByteLength", "OutputReportByteLength",
                         "FeatureReportByteLength")] + [("Reserved", w.USHORT * 17)] + [
                (name, w.USHORT) for name in
                ("NumberLinkCollectionNodes", "NumberInputButtonCaps", "NumberInputValueCaps",
                 "NumberInputDataIndices", "NumberOutputButtonCaps", "NumberOutputValueCaps",
                 "NumberOutputDataIndices", "NumberFeatureButtonCaps", "NumberFeatureValueCaps",
                 "NumberFeatureDataIndices")]

        self.Overlapped = Overlapped
        k = c.WinDLL("kernel32", use_last_error=True)
        hid = c.WinDLL("hid", use_last_error=True)
        k.CreateFileW.argtypes = [w.LPCWSTR, w.DWORD, w.DWORD, c.c_void_p, w.DWORD, w.DWORD, w.HANDLE]
        k.CreateFileW.restype = w.HANDLE
        k.CreateEventW.argtypes = [c.c_void_p, w.BOOL, w.BOOL, w.LPCWSTR]
        k.CreateEventW.restype = w.HANDLE
        k.CreateMutexW.argtypes = [c.c_void_p, w.BOOL, w.LPCWSTR]
        k.CreateMutexW.restype = w.HANDLE
        k.ReleaseMutex.argtypes = [w.HANDLE]
        k.CloseHandle.argtypes = [w.HANDLE]
        k.ResetEvent.argtypes = [w.HANDLE]
        k.WaitForSingleObject.argtypes = [w.HANDLE, w.DWORD]
        k.GetOverlappedResult.argtypes = [w.HANDLE, c.POINTER(Overlapped), c.POINTER(w.DWORD), w.BOOL]
        k.CancelIoEx.argtypes = [w.HANDLE, c.POINTER(Overlapped)]
        for name in ("ReadFile", "WriteFile"):
            getattr(k, name).argtypes = [w.HANDLE, c.c_void_p, w.DWORD,
                                        c.POINTER(w.DWORD), c.POINTER(Overlapped)]
        hid.HidD_GetAttributes.argtypes = [w.HANDLE, c.POINTER(Attributes)]
        hid.HidD_GetPreparsedData.argtypes = [w.HANDLE, c.POINTER(c.c_void_p)]
        hid.HidD_FreePreparsedData.argtypes = [c.c_void_p]
        hid.HidP_GetCaps.argtypes = [c.c_void_p, c.POINTER(Caps)]
        self._k = k
        # RGB may opt into the shared access required by this consumer-control
        # collection. A named mutex prevents two of our shared sessions; callers
        # must close Maono Link separately. Firmware callers retain share=0.
        if self.allow_system_shared_access:
            import hashlib
            suffix = hashlib.sha256(self.path.lower().encode("utf-8")).hexdigest()[:32]
            mutex = k.CreateMutexW(None, True, "Local\\CodexDM30RGB_" + suffix)
            error = c.get_last_error()
            if not mutex:
                raise HidError(f"Cannot create RGB session mutex: {error}")
            if error == 183:
                k.CloseHandle(mutex)
                raise HidError("Another RGB session already owns this microphone")
            self._session_mutex = mutex
        share = 3 if self.allow_system_shared_access else 0
        handle = k.CreateFileW(self.path, 0xC0000000, share, None, 3, 0x40000000, None)
        if handle == c.c_void_p(-1).value:
            error = c.get_last_error()
            self.close()
            mode = "system-shared" if self.allow_system_shared_access else "exclusive"
            raise HidError(f"Cannot acquire {mode} HID access: {error}")
        self.handle = handle
        try:
            attributes = Attributes(Size=c.sizeof(Attributes))
            if not hid.HidD_GetAttributes(handle, c.byref(attributes)):
                raise HidError("Cannot read HID attributes")
            if (attributes.VendorID, attributes.ProductID) != (0x352F, 0x0101):
                raise HidError("Actual HID attributes do not match original DM30")
            prep = c.c_void_p()
            if not hid.HidD_GetPreparsedData(handle, c.byref(prep)):
                raise HidError("Cannot read HID report capabilities")
            try:
                caps = Caps()
                if hid.HidP_GetCaps(prep, c.byref(caps)) != 0x00110000:
                    raise HidError("Invalid HID capability result")
                if (caps.InputReportByteLength, caps.OutputReportByteLength,
                        caps.UsagePage, caps.Usage) != (64, 64, 0x0C, 1):
                    raise HidError("Unexpected DM30 HID report layout")
            finally:
                hid.HidD_FreePreparsedData(prep)
            self.event = k.CreateEventW(None, True, False, None)
            if not self.event:
                raise HidError("Cannot allocate overlapped event")
        except Exception:
            self.close()
            raise
        return self

    def _transfer(self, operation, buffer, timeout_ms):
        if self.handle is None or self.event is None:
            raise HidError("HID transport is not open")
        c, w, k = self.c, self.w, self._k
        k.ResetEvent(self.event)
        ov = self.Overlapped(hEvent=self.event)
        count = w.DWORD()
        ok = getattr(k, operation)(self.handle, buffer, len(buffer), c.byref(count), c.byref(ov))
        if not ok:
            error = c.get_last_error()
            if error != 997:
                raise HidError(f"{operation} failed: {error}")
            if k.WaitForSingleObject(self.event, timeout_ms) != 0:
                k.CancelIoEx(self.handle, c.byref(ov))
                k.GetOverlappedResult(self.handle, c.byref(ov), c.byref(count), True)
                raise TimeoutError(f"{operation} timed out; no automatic retry")
            if not k.GetOverlappedResult(self.handle, c.byref(ov), c.byref(count), False):
                raise HidError(f"{operation} completion failed: {c.get_last_error()}")
        return count.value

    def write_report(self, data: bytes):
        if not isinstance(data, bytes) or len(data) != 64 or data[0] != 0x4B:
            raise HidError("Only complete64-byte report4B is accepted")
        buffer = self.c.create_string_buffer(data, 64)
        if self._transfer("WriteFile", buffer, 1000) != 64:
            raise HidError("Short HID write; session must be aborted")

    def read_report(self, timeout_ms=1000) -> bytes:
        buffer = self.c.create_string_buffer(64)
        count = self._transfer("ReadFile", buffer, timeout_ms)
        if count != 64:
            raise HidError("Short HID read; not a validated response")
        return bytes(buffer.raw)

    def close(self):
        if self._k is not None:
            if self.event is not None:
                self._k.CloseHandle(self.event)
                self.event = None
            if self.handle is not None:
                self._k.CloseHandle(self.handle)
                self.handle = None
            if self._session_mutex is not None:
                self._k.ReleaseMutex(self._session_mutex)
                self._k.CloseHandle(self._session_mutex)
                self._session_mutex = None

    def __enter__(self):
        return self.open()

    def __exit__(self, *unused):
        self.close()
