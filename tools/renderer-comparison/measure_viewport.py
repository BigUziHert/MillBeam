"""Capture only an uncovered viewport of the foreground benchmark window."""
import ctypes as c
from ctypes import wintypes as w
from pathlib import Path
import struct
import zlib
import time
import json

def capture_view(info, path):
    user=c.WinDLL('user32',use_last_error=True);gdi=c.WinDLL('gdi32',use_last_error=True)
    dwm=c.WinDLL('dwmapi')
    def define(dll,name,args,result):
        f=getattr(dll,name);f.argtypes=args;f.restype=result;return f
    define(user,'GetForegroundWindow',[],w.HWND)
    define(user,'GetWindow',[w.HWND,w.UINT],w.HWND)
    define(user,'GetWindowRect',[w.HWND,c.POINTER(w.RECT)],w.BOOL)
    define(user,'GetWindowThreadProcessId',[w.HWND,c.POINTER(w.DWORD)],w.DWORD)
    define(user,'GetClassNameW',[w.HWND,w.LPWSTR,c.c_int],c.c_int)
    define(user,'SetForegroundWindow',[w.HWND],w.BOOL)
    define(user,'BringWindowToTop',[w.HWND],w.BOOL)
    define(user,'SetWindowPos',[w.HWND,w.HWND,c.c_int,c.c_int,c.c_int,c.c_int,w.UINT],w.BOOL)
    define(user,'AttachThreadInput',[w.DWORD,w.DWORD,w.BOOL],w.BOOL)
    define(user,'IsWindowVisible',[w.HWND],w.BOOL)
    define(user,'GetDC',[w.HWND],w.HDC);define(user,'ReleaseDC',[w.HWND,w.HDC],c.c_int)
    define(gdi,'CreateCompatibleDC',[w.HDC],w.HDC)
    define(gdi,'CreateCompatibleBitmap',[w.HDC,c.c_int,c.c_int],w.HBITMAP)
    define(gdi,'SelectObject',[w.HDC,w.HGDIOBJ],w.HGDIOBJ)
    define(gdi,'BitBlt',[w.HDC,c.c_int,c.c_int,c.c_int,c.c_int,w.HDC,c.c_int,c.c_int,w.DWORD],w.BOOL)
    define(gdi,'GetDIBits',[w.HDC,w.HBITMAP,w.UINT,w.UINT,c.c_void_p,c.c_void_p,w.UINT],c.c_int)
    define(gdi,'DeleteDC',[w.HDC],w.BOOL);define(gdi,'DeleteObject',[w.HGDIOBJ],w.BOOL)
    define(dwm,'DwmGetWindowAttribute',[w.HWND,w.DWORD,c.c_void_p,w.DWORD],c.c_long)
    hwnd=info['hwnd'];x=info['viewportX'];y=info['viewportY'];width=info['width'];height=info['height']
    def describe(window):
        pid=w.DWORD();thread=user.GetWindowThreadProcessId(window,c.byref(pid))
        cls=c.create_unicode_buffer(200);user.GetClassNameW(window,cls,200)
        return dict(hwnd=window,pid=pid.value,thread=thread,windowClass=cls.value)
    def blocker():
        front=user.GetForegroundWindow()
        if front!=hwnd and (not front or describe(front)['pid']!=info['process']):
            return dict(reason='differentForeground',window=describe(front) if front else None)
        other=user.GetWindow(hwnd,3)  # GW_HWNDPREV, windows higher in Z order
        while other:
            if user.IsWindowVisible(other) and describe(other)['pid']!=info['process']:
                cloak=w.DWORD()
                hidden=dwm.DwmGetWindowAttribute(other,14,c.byref(cloak),4)==0 and cloak.value!=0
                rect=w.RECT()
                if not hidden and user.GetWindowRect(other,c.byref(rect)):
                    if max(x,rect.left)<min(x+width,rect.right) and max(y,rect.top)<min(y+height,rect.bottom):
                        return dict(reason='overlappingWindow',window=describe(other),rect=[rect.left,rect.top,rect.right,rect.bottom])
            other=user.GetWindow(other,3)
        return None
    def activate():
        # Scope focus changes to our benchmark window. Temporarily connect the current
        # queue to the foreground queue if Windows rejected normal foreground activation.
        user.BringWindowToTop(hwnd);user.SetForegroundWindow(hwnd)
        front=user.GetForegroundWindow()
        if front and front!=hwnd:
            current=c.windll.kernel32.GetCurrentThreadId()
            other=describe(front)['thread']
            if current!=other and user.AttachThreadInput(current,other,True):
                try:user.BringWindowToTop(hwnd);user.SetForegroundWindow(hwnd)
                finally:user.AttachThreadInput(current,other,False)
    def save_blockers(entries):
        Path(path).with_name('viewport-focus.json').write_text(json.dumps(entries,indent=2),encoding='utf-8')
    events=[]
    if blocked:=blocker():
        events.append(blocked)
        activate()
    # A topmost window remains scoped to the test process and vanishes on exit.
    # Keep this mode only if otherwise a window covers the actual viewport.
    raised=False
    deadline=time.monotonic()+8
    while blocked:=blocker():
        if not events or events[-1]!=blocked:events.append(blocked)
        if not raised:
            user.SetWindowPos(hwnd,c.c_void_p(-1),0,0,0,0,3)
            activate();raised=True
        if time.monotonic()>=deadline:
            save_blockers(events)
            raise RuntimeError(f'Unobstructed foreground viewport required. {blocked}. See viewport-focus.json.')
        time.sleep(.1)
    save_blockers(dict(previousBlockers=events,temporarilyTopmost=raised,foreground=describe(user.GetForegroundWindow())))
    dc=user.GetDC(None);mem=gdi.CreateCompatibleDC(dc);bmp=gdi.CreateCompatibleBitmap(dc,width,height);old=gdi.SelectObject(mem,bmp)
    try:
        if not gdi.BitBlt(mem,0,0,width,height,dc,x,y,0x00CC0020):raise c.WinError(c.get_last_error())
        if blocked:=blocker():raise RuntimeError(f'Foreground changed during viewport capture; discarded: {blocked}')
        gdi.SelectObject(mem,old); old=None
        # A negative bitmap height asks for top-down BGRA pixels. The desktop crop never leaves this process.
        header=struct.pack('<IiiHHIIiiII',40,width,-height,1,32,0,0,0,0,0,0)
        data=c.create_string_buffer(width*height*4)
        if gdi.GetDIBits(dc,bmp,0,height,data,header,0)!=height:raise c.WinError(c.get_last_error())
        bgra=data.raw; rgb=bytearray(width*height*3)
        def word(start,count):
            value=0
            for bit in range(count):
                offset=(6*width + 5 + 2*(start+bit))*4
                value|=(sum(bgra[offset:offset+3])//3>128)<<bit
            return value
        sync,view,render,check=word(0,16),word(16,32),word(48,32),word(80,16)
        decoded=dict(sync=sync,view=view,render=render,checksum=check,
                     valid=sync==0xCAFE and check==((view^render^0xA55A)&0xffff),
                     matchesSettledView=view==info.get('settledView') if 'settledView' in info else None)
        Path(path).with_name('settled-stamp.json').write_text(json.dumps(decoded,indent=2),encoding='utf-8')
        rgb[0::3]=bgra[2::4];rgb[1::3]=bgra[1::4];rgb[2::3]=bgra[0::4]
        def chunk(tag,payload):return struct.pack('>I',len(payload))+tag+payload+struct.pack('>I',zlib.crc32(tag+payload))
        scan=b''.join(b'\0'+rgb[i:i+width*3] for i in range(0,len(rgb),width*3))
        png=b'\x89PNG\r\n\x1a\n'+chunk(b'IHDR',struct.pack('>IIBBBBB',width,height,8,2,0,0,0))+chunk(b'IDAT',zlib.compress(scan,3))+chunk(b'IEND',b'')
        Path(path).write_bytes(png)
    finally:
        if old:gdi.SelectObject(mem,old)
        if bmp:gdi.DeleteObject(bmp)
        if mem:gdi.DeleteDC(mem)
        if dc:user.ReleaseDC(None,dc)
        if raised:user.SetWindowPos(hwnd,c.c_void_p(-2),0,0,0,0,3|0x10)
