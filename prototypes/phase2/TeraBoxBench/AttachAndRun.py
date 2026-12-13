import ctypes
import json
import sys
import time
from pathlib import Path

import comtypes.client as cl
from comtypes.gen import UIAutomationClient as ui

pid = int(sys.argv[1])
out = Path(sys.argv[2])
automation = cl.CreateObject(ui.CUIAutomation, interface=ui.IUIAutomation)
user32 = ctypes.windll.user32

def window():
    found = []
    @ctypes.WINFUNCTYPE(ctypes.c_bool, ctypes.c_void_p, ctypes.c_void_p)
    def visit(handle, _):
        owner = ctypes.c_ulong()
        user32.GetWindowThreadProcessId(handle, ctypes.byref(owner))
        title = ctypes.create_unicode_buffer(256)
        user32.GetWindowTextW(handle, title, 256)
        if owner.value == pid and user32.IsWindowVisible(handle) and title.value.startswith("TeraBox streaming benchmark"):
            found.append(handle)
        return True
    user32.EnumWindows(visit, 0)
    return found[0] if len(found) == 1 else None

def item(root, automation_id):
    return root.FindFirst(4, automation.CreatePropertyCondition(30011, automation_id))

last_click = 0
start = time.monotonic()
while time.monotonic() - start < 48 * 3600:
    handle = window()
    if not handle:
        break
    root = automation.ElementFromHandle(handle)
    status_item = item(root, "BenchStatus")
    status = status_item.CurrentName if status_item else ""
    with out.open("a", encoding="utf-8") as log:
        log.write(json.dumps({"utc": time.time(), "status": status}, ensure_ascii=True) + "\n")
    if any(text in status.lower() for text in ("benchmark completed", "benchmark stopped safely", "benchmark canceled")):
        break
    button = item(root, "StartBenchmark")
    now = time.monotonic()
    if button and button.CurrentIsEnabled and now - last_click >= 12:
        button.GetCurrentPattern(10000).QueryInterface(ui.IUIAutomationInvokePattern).Invoke()
        last_click = now
    time.sleep(2)
