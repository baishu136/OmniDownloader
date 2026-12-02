// Owned prototype/client stacks only. No dump, image or background pixel is written.
#define NOMINMAX
#include <windows.h>
#include <tlhelp32.h>
#include <dbghelp.h>
#include <psapi.h>
#include <iostream>
#include <vector>
#include <string>
int wmain(int argc,wchar_t** argv){
 if(argc!=2&&argc!=3)return 2;DWORD pid=wcstoul(argv[1],nullptr,10);
 auto process=OpenProcess(PROCESS_QUERY_INFORMATION|PROCESS_VM_READ,FALSE,pid);if(!process)return 3;
 wchar_t filename[32768]{};GetModuleFileNameExW(process,nullptr,filename,32768);
 auto name=std::wstring(filename);
 if(argc==3){auto expected=std::wstring(argv[2]);for(auto& c:expected)if(c==L'/')c=L'\\';if(_wcsicmp(filename,expected.c_str())!=0||name.substr(name.find_last_of(L"\\")+1)!=L"OmniDownloader_WinUI.exe")return 4;}
 else if(name.size()<21||name.substr(name.find_last_of(L"\\")+1)!=L"MaterialPrototype.exe")return 4;
 SymSetOptions(SYMOPT_DEFERRED_LOADS|SYMOPT_UNDNAME|SYMOPT_NO_PROMPTS);SymInitialize(process,nullptr,TRUE);
 auto snapshot=CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD,0);THREADENTRY32 entry{sizeof(entry)};
 if(Thread32First(snapshot,&entry))do{if(entry.th32OwnerProcessID!=pid)continue;
  auto thread=OpenThread(THREAD_GET_CONTEXT|THREAD_SUSPEND_RESUME|THREAD_QUERY_INFORMATION,FALSE,entry.th32ThreadID);if(!thread)continue;
  std::vector<DWORD64> addresses;
  if(SuspendThread(thread)!=(DWORD)-1){CONTEXT context{};context.ContextFlags=CONTEXT_FULL;
   if(GetThreadContext(thread,&context)){STACKFRAME64 frame{};frame.AddrPC={context.Rip,0,AddrModeFlat};frame.AddrStack={context.Rsp,0,AddrModeFlat};frame.AddrFrame={context.Rbp,0,AddrModeFlat};
    for(int i=0;i<20&&StackWalk64(IMAGE_FILE_MACHINE_AMD64,process,thread,&frame,&context,nullptr,SymFunctionTableAccess64,SymGetModuleBase64,nullptr);i++){if(!frame.AddrPC.Offset)break;addresses.push_back(frame.AddrPC.Offset);}}
   ResumeThread(thread);
  }
  CloseHandle(thread);std::cout<<"THREAD "<<entry.th32ThreadID<<"\n";
  for(auto address:addresses){char buffer[sizeof(SYMBOL_INFO)+512]{};auto symbol=(SYMBOL_INFO*)buffer;symbol->SizeOfStruct=sizeof(SYMBOL_INFO);symbol->MaxNameLen=511;DWORD64 offset=0;
   IMAGEHLP_MODULE64 module{};module.SizeOfStruct=sizeof(module);SymGetModuleInfo64(process,address,&module);
   std::cout<<"  "<<module.ModuleName<<"!";if(SymFromAddr(process,address,&offset,symbol))std::cout<<symbol->Name<<"+"<<std::hex<<offset;else std::cout<<std::hex<<(address-module.BaseOfImage);std::cout<<std::dec<<"\n";}
 }while(Thread32Next(snapshot,&entry));
 CloseHandle(snapshot);SymCleanup(process);CloseHandle(process);return 0;
}
