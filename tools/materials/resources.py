"""Read process/PDH counters and WM_NULL response times; no graphics capture."""
import argparse,ctypes,json,os,pathlib,statistics,time
from ctypes import wintypes as w

p=argparse.ArgumentParser();p.add_argument('--pid',type=int,required=True);p.add_argument('--seconds',type=float,default=15);p.add_argument('--output',type=pathlib.Path,required=True);a=p.parse_args()
k=ctypes.WinDLL('kernel32',use_last_error=True);u=ctypes.WinDLL('user32',use_last_error=True);ps=ctypes.WinDLL('psapi');pdh=ctypes.WinDLL('pdh')
k.OpenProcess.argtypes=[w.DWORD,w.BOOL,w.DWORD];k.OpenProcess.restype=w.HANDLE
handle=k.OpenProcess(0x410,False,a.pid);assert handle,'Target process unavailable'
k.QueryFullProcessImageNameW.argtypes=[w.HANDLE,w.DWORD,w.LPWSTR,ctypes.POINTER(w.DWORD)]
name=ctypes.create_unicode_buffer(32768);size=w.DWORD(len(name));assert k.QueryFullProcessImageNameW(handle,0,name,ctypes.byref(size))
assert pathlib.Path(name.value).name=='OmniDownloader_WinUI.exe','Only the owned test client is supported'
class Memory(ctypes.Structure):_fields_=[('cb',w.DWORD),('faults',w.DWORD)]+[(n,ctypes.c_size_t)for n in ['peakWorking','working','peakPaged','paged','peakNonpaged','nonpaged','pagefile','peakPagefile','private']]
ps.GetProcessMemoryInfo.argtypes=[w.HANDLE,ctypes.POINTER(Memory),w.DWORD]
k.GetProcessTimes.argtypes=[w.HANDLE,ctypes.POINTER(w.FILETIME),ctypes.POINTER(w.FILETIME),ctypes.POINTER(w.FILETIME),ctypes.POINTER(w.FILETIME)]
def cpu(target=handle):
 if not target:return None
 c,e,kernel,user=[w.FILETIME()for _ in range(4)]
 if not k.GetProcessTimes(target,ctypes.byref(c),ctypes.byref(e),ctypes.byref(kernel),ctypes.byref(user)):return None
 return sum((v.dwHighDateTime<<32)+v.dwLowDateTime for v in [kernel,user])/10000
class ProcessEntry(ctypes.Structure):_fields_=[('size',w.DWORD),('usage',w.DWORD),('pid',w.DWORD),('heap',ctypes.c_size_t),('module',w.DWORD),('threads',w.DWORD),('parent',w.DWORD),('priority',w.LONG),('flags',w.DWORD),('name',w.WCHAR*260)]
k.CreateToolhelp32Snapshot.argtypes=[w.DWORD,w.DWORD];k.CreateToolhelp32Snapshot.restype=w.HANDLE
k.Process32FirstW.argtypes=[w.HANDLE,ctypes.POINTER(ProcessEntry)];k.Process32NextW.argtypes=k.Process32FirstW.argtypes
snapshot=k.CreateToolhelp32Snapshot(2,0);entry=ProcessEntry();entry.size=ctypes.sizeof(entry);dwm_pid=0
if k.Process32FirstW(snapshot,ctypes.byref(entry)):
 while True:
  if entry.name.lower()=='dwm.exe':dwm_pid=entry.pid;break
  if not k.Process32NextW(snapshot,ctypes.byref(entry)):break
k.CloseHandle.argtypes=[w.HANDLE];k.CloseHandle(snapshot);dwm=k.OpenProcess(0x1000,False,dwm_pid)if dwm_pid else None
cb=ctypes.WINFUNCTYPE(w.BOOL,w.HWND,w.LPARAM);windows=[]
u.GetWindowThreadProcessId.argtypes=[w.HWND,ctypes.POINTER(w.DWORD)];u.GetClassNameW.argtypes=[w.HWND,w.LPWSTR,ctypes.c_int]
def visit(h,_):
 owner=w.DWORD();u.GetWindowThreadProcessId(h,ctypes.byref(owner));name=ctypes.create_unicode_buffer(256);u.GetClassNameW(h,name,256)
 if owner.value==a.pid and name.value=='WinUIDesktopWin32WindowClass':windows.append(h)
 return True
u.EnumWindows(cb(visit),0);assert windows,'No owned WinUI window'
u.SendMessageTimeoutW.argtypes=[w.HWND,w.UINT,w.WPARAM,w.LPARAM,w.UINT,w.UINT,ctypes.POINTER(ctypes.c_size_t)];u.SendMessageTimeoutW.restype=ctypes.c_size_t
class Value(ctypes.Structure):_fields_=[('status',w.DWORD),('value',ctypes.c_double)]
class Item(ctypes.Structure):_fields_=[('name',w.LPWSTR),('value',Value)]
pdh.PdhOpenQueryW.argtypes=[w.LPCWSTR,ctypes.c_size_t,ctypes.POINTER(w.HANDLE)]
pdh.PdhAddEnglishCounterW.argtypes=[w.HANDLE,w.LPCWSTR,ctypes.c_size_t,ctypes.POINTER(w.HANDLE)]
pdh.PdhCollectQueryData.argtypes=[w.HANDLE]
pdh.PdhGetFormattedCounterArrayW.argtypes=[w.HANDLE,w.DWORD,ctypes.POINTER(w.DWORD),ctypes.POINTER(w.DWORD),ctypes.c_void_p]
query=w.HANDLE();counter=w.HANDLE();available=pdh.PdhOpenQueryW(None,0,ctypes.byref(query))==0 and pdh.PdhAddEnglishCounterW(query,r'\GPU Engine(*)\Utilization Percentage',0,ctypes.byref(counter))==0
if available:pdh.PdhCollectQueryData(query)
def gpu():
 if not available or pdh.PdhCollectQueryData(query):return None,None
 size=w.DWORD();count=w.DWORD();pdh.PdhGetFormattedCounterArrayW(counter,0x200,ctypes.byref(size),ctypes.byref(count),None)
 if not size.value:return None,None
 data=ctypes.create_string_buffer(size.value)
 if pdh.PdhGetFormattedCounterArrayW(counter,0x200,ctypes.byref(size),ctypes.byref(count),data):return None,None
 items=ctypes.cast(data,ctypes.POINTER(Item));app_values=[];dwm_values=[]
 for i in range(count.value):
  if items[i].value.status not in (0,1):continue
  if f'pid_{a.pid}_' in items[i].name:app_values.append(items[i].value.value)
  if dwm_pid and f'pid_{dwm_pid}_' in items[i].name:dwm_values.append(items[i].value.value)
 return sum(app_values),sum(dwm_values) if dwm_pid else None
start=time.perf_counter();previous_cpu=cpu();previous_dwm=cpu(dwm);previous_time=start;rows=[]
try:
 while time.perf_counter()-start<a.seconds:
  time.sleep(.2);now=time.perf_counter();current=cpu();memory=Memory();memory.cb=ctypes.sizeof(memory);assert ps.GetProcessMemoryInfo(handle,ctypes.byref(memory),memory.cb)
  before=time.perf_counter();result=ctypes.c_size_t();responsive=bool(u.SendMessageTimeoutW(windows[0],0,0,0,3,150,ctypes.byref(result)));latency=(time.perf_counter()-before)*1000
  app_gpu,dwm_gpu=gpu();current_dwm=cpu(dwm);dwm_cpu=(current_dwm-previous_dwm)/((now-previous_time)*1000*os.cpu_count())*100 if current_dwm is not None and previous_dwm is not None else None
  rows.append(dict(seconds=now-start,cpuPercent=(current-previous_cpu)/((now-previous_time)*1000*os.cpu_count())*100,privateMiB=memory.private/1048576,workingMiB=memory.working/1048576,gpuPercent=app_gpu,dwmGpuPercent=dwm_gpu,dwmCpuPercent=dwm_cpu,uiResponseMs=latency,responsive=responsive));previous_cpu=current;previous_dwm=current_dwm;previous_time=now
 def percentile(values,fraction):return sorted(values)[int((len(values)-1)*fraction)]
 result=dict(pid=a.pid,seconds=time.perf_counter()-start,logicalProcessors=os.cpu_count(),method='PDH GPU Engine sums; process CPU normalized to whole machine; private bytes; WM_NULL round trip (not frame time)',cpuMean=statistics.mean(r['cpuPercent']for r in rows),gpuP95=percentile([r['gpuPercent'] for r in rows if r['gpuPercent'] is not None],.95) if any(r['gpuPercent'] is not None for r in rows) else None,privateStartMiB=rows[0]['privateMiB'],privateEndMiB=rows[-1]['privateMiB'],uiResponseP95Ms=percentile([r['uiResponseMs']for r in rows],.95),responsive=all(r['responsive']for r in rows),samples=rows)
 result['dwmGpuP95']=percentile([r['dwmGpuPercent']for r in rows if r['dwmGpuPercent']is not None],.95) if any(r['dwmGpuPercent']is not None for r in rows)else None
 result['dwmCpuMean']=statistics.mean(r['dwmCpuPercent']for r in rows if r['dwmCpuPercent']is not None)if any(r['dwmCpuPercent']is not None for r in rows)else None
 a.output.parent.mkdir(parents=True,exist_ok=True);a.output.write_text(json.dumps(result,indent=2));print(json.dumps({k:v for k,v in result.items()if k!='samples'}))
finally:
 k.CloseHandle.argtypes=[w.HANDLE];k.CloseHandle(handle)
 if dwm:k.CloseHandle(dwm)
 if query:pdh.PdhCloseQuery.argtypes=[w.HANDLE];pdh.PdhCloseQuery(query)
