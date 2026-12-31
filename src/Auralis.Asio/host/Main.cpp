// SPDX-License-Identifier: GPL-3.0-only
#define NOMINMAX
#include <Windows.h>
#include <objbase.h>
#include <atomic>
#include <iomanip>
#include <iostream>
#include <sstream>
#include <stdexcept>
#include <string>
#include <vector>
#include "iasiodrv.h"
#include "../common/Bridge.h"
#include "../common/SampleConversion.h"
using namespace auralis;
static std::string Utf8(const std::wstring& value) {
    if(value.empty())return {};int length=WideCharToMultiByte(CP_UTF8,0,value.data(),int(value.size()),nullptr,0,nullptr,nullptr);
    std::string text(length,0);WideCharToMultiByte(CP_UTF8,0,value.data(),int(value.size()),text.data(),length,nullptr,nullptr);return text;
}
static std::string Json(const std::string& value) {
    std::ostringstream text;text<<'"';for(unsigned char c:value){switch(c){case '"':text<<"\\\"";break;case '\\':text<<"\\\\";break;case '\n':text<<"\\n";break;case '\r':text<<"\\r";break;case '\t':text<<"\\t";break;default:if(c<32)text<<"\\u"<<std::hex<<std::setw(4)<<std::setfill('0')<<int(c)<<std::dec;else text<<c;}}text<<'"';return text.str();
}
static void Require(bool condition,const std::string& error){if(!condition)throw std::runtime_error(error);}
static void Check(ASIOError result,const char* operation){if(result!=ASE_OK&&result!=ASE_SUCCESS)throw std::runtime_error(std::string(operation)+" failed (ASIO "+std::to_string(result)+").");}
struct Options{std::wstring command=L"--list",clsid,map=L"Local\\Auralis.Host.Manual",virtualDll;uint32_t rate=48000,capture=6,render=6,block=256;};
static Options Parse(int argc,wchar_t** argv){Options o;for(int i=1;i<argc;++i){std::wstring arg=argv[i];auto next=[&](){Require(i+1<argc,"Missing command argument.");return std::wstring(argv[++i]);};
    if(arg==L"--list"||arg==L"--probe"||arg==L"--run"||arg==L"--self-test"||arg==L"--control-panel"||arg==L"--test-ipc-echo")o.command=arg;
    else if(arg==L"--clsid")o.clsid=next();else if(arg==L"--map")o.map=next();else if(arg==L"--virtual")o.virtualDll=next();
    else if(arg==L"--rate")o.rate=std::stoul(next());else if(arg==L"--capture-channels")o.capture=std::stoul(next());else if(arg==L"--render-channels")o.render=std::stoul(next());else if(arg==L"--block")o.block=std::stoul(next());else throw std::runtime_error("Unknown argument: "+Utf8(arg));}return o;
}
static void ListDrivers(){std::cout<<'[';bool first=true;for(HKEY root:{HKEY_LOCAL_MACHINE,HKEY_CURRENT_USER}){HKEY base=nullptr;if(RegOpenKeyExW(root,L"SOFTWARE\\ASIO",0,KEY_READ|KEY_WOW64_64KEY,&base)!=ERROR_SUCCESS)continue;
    for(DWORD index=0;;++index){wchar_t name[256];DWORD length=256;LONG result=RegEnumKeyExW(base,index,name,&length,nullptr,nullptr,nullptr,nullptr);if(result==ERROR_NO_MORE_ITEMS)break;if(result!=ERROR_SUCCESS)continue;
        HKEY key=nullptr;if(RegOpenKeyExW(base,name,0,KEY_READ|KEY_WOW64_64KEY,&key)!=ERROR_SUCCESS)continue;wchar_t id[128]={},description[512]={};DWORD bytes=sizeof(id),type=0;
        LONG idResult=RegGetValueW(key,nullptr,L"CLSID",RRF_RT_REG_SZ,&type,id,&bytes);bytes=sizeof(description);LONG descriptionResult=RegGetValueW(key,nullptr,L"Description",RRF_RT_REG_SZ,&type,description,&bytes);if(descriptionResult!=ERROR_SUCCESS)description[0]=0;RegCloseKey(key);
        if(idResult!=ERROR_SUCCESS)continue;if(!first)std::cout<<',';first=false;std::cout<<"{\"id\":"<<Json(Utf8(id))<<",\"name\":"<<Json(Utf8(description[0]?description:name))<<",\"architecture\":\"x64\"}";}
    RegCloseKey(base);}std::cout<<"]\n";
}
struct Driver{IASIO* value=nullptr;HMODULE module=nullptr;HWND window=nullptr;bool buffers=false,started=false;
    Driver(){window=CreateWindowExW(0,L"STATIC",L"Auralis ASIO host",WS_OVERLAPPED,0,0,1,1,nullptr,nullptr,GetModuleHandleW(nullptr),nullptr);Require(window!=nullptr,"Cannot create the ASIO host window.");}
    void Load(const std::wstring& id,const std::wstring& file={}){CLSID classId{};Require(SUCCEEDED(CLSIDFromString(id.c_str(),&classId)),"Invalid ASIO CLSID.");HRESULT hr;
        if(file.empty())hr=CoCreateInstance(classId,nullptr,CLSCTX_INPROC_SERVER,classId,reinterpret_cast<void**>(&value));
        else{module=LoadLibraryW(file.c_str());Require(module!=nullptr,"Cannot load virtual ASIO test DLL.");auto get=reinterpret_cast<HRESULT(STDAPICALLTYPE*)(REFCLSID,REFIID,LPVOID*)>(GetProcAddress(module,"DllGetClassObject"));Require(get!=nullptr,"Missing DllGetClassObject.");IClassFactory* factory=nullptr;hr=get(classId,IID_IClassFactory,reinterpret_cast<void**>(&factory));if(SUCCEEDED(hr)){hr=factory->CreateInstance(nullptr,classId,reinterpret_cast<void**>(&value));factory->Release();}}
        Require(SUCCEEDED(hr)&&value,"Cannot instantiate ASIO driver (HRESULT "+std::to_string(uint32_t(hr))+").");Require(value->init(window)!=0,"ASIO init failed.");}
    ~Driver(){if(value){if(started)value->stop();if(buffers)value->disposeBuffers();value->Release();}if(module)FreeLibrary(module);if(window)DestroyWindow(window);}
};
static void Probe(Driver& driver){ASIOInt32 in=0,out=0,min=0,max=0,preferred=0,granularity=0,inputLatency=0,outputLatency=0;ASIOSampleRate rate=0;char name[32]={};
    driver.value->getDriverName(name);Check(driver.value->getChannels(&in,&out),"getChannels");Check(driver.value->getBufferSize(&min,&max,&preferred,&granularity),"getBufferSize");Check(driver.value->getSampleRate(&rate),"getSampleRate");driver.value->getLatencies(&inputLatency,&outputLatency);
    std::cout<<"{\"name\":"<<Json(name)<<",\"inputChannels\":"<<in<<",\"outputChannels\":"<<out<<",\"sampleRate\":"<<rate<<",\"minimumBufferFrames\":"<<min<<",\"maximumBufferFrames\":"<<max<<",\"preferredBufferFrames\":"<<preferred<<",\"bufferGranularity\":"<<granularity<<",\"inputLatencyFrames\":"<<inputLatency<<",\"outputLatencyFrames\":"<<outputLatency<<",\"supportedRates\":[";
    bool first=true;for(uint32_t r:{32000,44100,48000,64000,88200,96000,128000,176400,192000,256000,352800,384000})if(driver.value->canSampleRate(r)==ASE_OK){if(!first)std::cout<<',';first=false;std::cout<<r;}
    std::cout<<"],\"channels\":[";first=true;for(int direction=0;direction<2;++direction)for(ASIOInt32 c=0;c<(direction?out:in);++c){ASIOChannelInfo info{};info.channel=c;info.isInput=direction?ASIOFalse:ASIOTrue;if(driver.value->getChannelInfo(&info)!=ASE_OK)continue;if(!first)std::cout<<',';first=false;std::cout<<"{\"index\":"<<c<<",\"isInput\":"<<(direction?"false":"true")<<",\"name\":"<<Json(info.name)<<",\"sampleType\":"<<info.type<<",\"supported\":"<<(Describe(info.type).bytes?"true":"false")<<'}';}std::cout<<"]}\n";
}
class Processor{
    static inline std::atomic<Processor*> current_{nullptr};Driver& owner_;IASIO* driver_;Bridge& bridge_;uint32_t frames_,capture_,render_;bool outputReady_=false;std::atomic<bool> active_{false};
    std::vector<ASIOBufferInfo> buffers_;std::vector<SampleFormat> formats_;std::vector<float> input_,output_;ASIOCallbacks callbacks_{};
    static void Switch(ASIOInt32 index,ASIOBool){if(auto current=current_.load(std::memory_order_acquire))current->Process(index);}
    static ASIOTime* SwitchTime(ASIOTime* time,ASIOInt32 index,ASIOBool direct){Switch(index,direct);return time;}
    static void RateChanged(ASIOSampleRate rate){auto current=current_.load(std::memory_order_acquire);if(current&&std::abs(rate-current->bridge_.header()->sampleRate)>0.5)InterlockedExchange(&current->bridge_.header()->resetRequested,2);}
    static ASIOInt32 Message(ASIOInt32 selector,ASIOInt32 value,void*,double*){
        if(selector==kAsioSelectorSupported)return value==kAsioEngineVersion||value==kAsioResetRequest||value==kAsioResyncRequest||value==kAsioSupportsTimeInfo||value==kAsioOverload;
        if(selector==kAsioEngineVersion)return 2;if(selector==kAsioSupportsTimeInfo)return 1;
        auto current=current_.load(std::memory_order_acquire);
        if(current&&(selector==kAsioResetRequest||selector==kAsioResyncRequest)){InterlockedExchange(&current->bridge_.header()->resetRequested,2);return 1;}
        if(current&&selector==kAsioOverload){InterlockedIncrement64(&current->bridge_.header()->render.underruns);return 1;}return 0;
    }
    void Process(ASIOInt32 index){if(index<0||index>1||!active_.load(std::memory_order_acquire))return;
        for(uint32_t c=0;c<capture_;++c)for(uint32_t f=0;f<frames_;++f)input_[uint64_t(f)*capture_+c]=DecodeSample(buffers_[c].buffers[index],f,formats_[c]);
        if(capture_)bridge_.WriteCapture(input_.data(),frames_);if(render_)bridge_.ReadRender(output_.data(),frames_);
        for(uint32_t c=0;c<render_;++c)for(uint32_t f=0;f<frames_;++f)EncodeSample(buffers_[capture_+c].buffers[index],f,formats_[capture_+c],output_[uint64_t(f)*render_+c]);
        if(outputReady_)driver_->outputReady();auto h=bridge_.header();InterlockedIncrement64(&h->callbacks);InterlockedAdd64(&h->processedFrames,frames_);LARGE_INTEGER now;QueryPerformanceCounter(&now);InterlockedExchange64(&h->heartbeatCounter,now.QuadPart);
    }
public:
    Processor(Driver& driver,Bridge& bridge,const Options& o):owner_(driver),driver_(driver.value),bridge_(bridge),frames_(o.block),capture_(o.capture),render_(o.render){
        ASIOInt32 availableIn=0,availableOut=0,min=0,max=0,preferred=0,granularity=0;Check(driver_->getChannels(&availableIn,&availableOut),"getChannels");Require(capture_<=uint32_t(availableIn)&&render_<=uint32_t(availableOut),"Requested channels exceed this ASIO driver's available channels.");
        Check(driver_->getBufferSize(&min,&max,&preferred,&granularity),"getBufferSize");Require(frames_>=uint32_t(min)&&frames_<=uint32_t(max),"Requested buffer is outside this driver's range.");Require(granularity!=0||frames_==uint32_t(preferred),"This ASIO driver has a fixed preferred buffer size.");
        if(granularity==-1)Require((frames_&(frames_-1))==0,"This ASIO driver requires a power-of-two buffer.");else if(granularity>0)Require((frames_-min)%granularity==0,"Unsupported ASIO buffer granularity.");
        Check(driver_->canSampleRate(o.rate),"canSampleRate");Check(driver_->setSampleRate(o.rate),"setSampleRate");ASIOSampleRate actual=0;Check(driver_->getSampleRate(&actual),"getSampleRate");Require(std::abs(actual-o.rate)<0.5,"ASIO driver did not accept the selected sample rate.");
        buffers_.resize(capture_+render_);formats_.resize(buffers_.size());input_.resize(uint64_t(frames_)*capture_);output_.resize(uint64_t(frames_)*render_);
        for(uint32_t c=0;c<buffers_.size();++c){auto& buffer=buffers_[c];buffer.isInput=c<capture_;buffer.channelNum=c<capture_?c:c-capture_;ASIOChannelInfo info{};info.channel=buffer.channelNum;info.isInput=buffer.isInput;Check(driver_->getChannelInfo(&info),"getChannelInfo");formats_[c]=Describe(info.type);Require(formats_[c].bytes!=0,"Unsupported ASIO sample type (DSD is not PCM).");}
        Processor* expected=nullptr;Require(current_.compare_exchange_strong(expected,this),"One ASIO driver per helper process is supported.");callbacks_={Switch,RateChanged,Message,SwitchTime};
        try{Check(driver_->createBuffers(buffers_.data(),ASIOInt32(buffers_.size()),frames_,&callbacks_),"createBuffers");driver.buffers=true;for(const auto& buffer:buffers_)for(int b=0;b<2;++b)Require(buffer.buffers[b]!=nullptr,"The ASIO driver returned a null channel buffer.");outputReady_=driver_->outputReady()==ASE_OK;for(uint32_t c=capture_;c<buffers_.size();++c)for(int b=0;b<2;++b)std::memset(buffers_[c].buffers[b],0,uint64_t(frames_)*formats_[c].bytes);}
        catch(...){driver_->disposeBuffers();driver.buffers=false;current_=nullptr;throw;}
    }
    void Start(Driver& driver){active_.store(true,std::memory_order_release);ASIOError result=driver_->start();if(result!=ASE_OK&&result!=ASE_SUCCESS){active_=false;driver_->stop();Check(result,"start");}driver.started=true;InterlockedExchange(&bridge_.header()->nativeState,2);}
    void Stop(Driver& driver){active_.store(false,std::memory_order_release);if(driver.started){ASIOError result=driver_->stop();driver.started=false;Check(result,"stop");}}
    ~Processor(){active_.store(false,std::memory_order_release);if(owner_.started){driver_->stop();owner_.started=false;}if(owner_.buffers){driver_->disposeBuffers();owner_.buffers=false;}current_.store(nullptr,std::memory_order_release);}
};
static void Run(Driver& driver,const Options& o){Bridge bridge;std::string error;Require(bridge.Open(o.map.c_str(),o.rate,o.capture,o.render,o.block,Role::Native,error),error);
    try{InterlockedExchange(&bridge.header()->nativeState,1);Processor processor(driver,bridge,o);processor.Start(driver);
        while(!bridge.header()->resetRequested&&bridge.header()->engineState&&ProcessAlive(DWORD(bridge.header()->applicationProcessId))){MSG msg;while(PeekMessageW(&msg,nullptr,0,0,PM_REMOVE)){TranslateMessage(&msg);DispatchMessageW(&msg);}Sleep(5);}processor.Stop(driver);
        if(bridge.header()->resetRequested==2){bridge.SetError(2,"The ASIO driver requested a restart or changed its hardware clock. Stop and start the session.");return;}InterlockedExchange(&bridge.header()->nativeState,1);
    }catch(const std::exception& e){bridge.SetError(1,e.what());throw;}
}
static void ConversionTest(){for(ASIOSampleType type:{ASIOSTInt16MSB,ASIOSTInt24MSB,ASIOSTInt32MSB,ASIOSTFloat32MSB,ASIOSTFloat64MSB,ASIOSTInt32MSB16,ASIOSTInt32MSB18,ASIOSTInt32MSB20,ASIOSTInt32MSB24,ASIOSTInt16LSB,ASIOSTInt24LSB,ASIOSTInt32LSB,ASIOSTFloat32LSB,ASIOSTFloat64LSB,ASIOSTInt32LSB16,ASIOSTInt32LSB18,ASIOSTInt32LSB20,ASIOSTInt32LSB24}){
    auto format=Describe(type);uint8_t storage[64]={};int frame=0;for(float sample:{-1.f,-.75f,-.1234f,0.f,.1234f,.75f,.999f}){EncodeSample(storage,frame,format,sample);float decoded=DecodeSample(storage,frame,format);double tolerance=format.floating?1e-6:2./double(uint64_t(1)<<(format.bits-1));Require(std::abs(decoded-sample)<=tolerance,"ASIO PCM/float conversion round trip failed.");++frame;}EncodeSample(storage,0,format,NAN);Require(DecodeSample(storage,0,format)==0,"Nonfinite sample sanitization failed.");if(format.floating&&format.bytes==8){WriteWord(storage,format,0x7FEFFFFFFFFFFFFFULL);Require(DecodeSample(storage,0,format)==0,"Float64 samples exceeding Float32 range were not sanitized.");}}}
static void BridgeBoundaryTest(){
    Bridge application,native;std::string error;auto map=L"Local\\Auralis.BoundaryTest."+std::to_wstring(GetCurrentProcessId());
    Require(application.Open(map.c_str(),48000,2,2,256,Role::Application,error),error);Require(native.Open(map.c_str(),48000,2,2,256,Role::Native,error),error);
    float oldSamples[2]{.75f,-.75f},newSamples[2]{.25f,-.25f},returned[2]{};
    Require(application.WriteRender(oldSamples,1)==1,"Cannot prepare old render data.");InterlockedIncrement(&application.header()->renderDiscardEpoch);
    Require(native.ReadRender(returned,1)==0&&returned[0]==0&&returned[1]==0,"A resume epoch replayed stale render audio.");
    Require(application.WriteRender(newSamples,1)==1&&native.ReadRender(returned,1)==1&&returned[0]==newSamples[0]&&returned[1]==newSamples[1],"A resume epoch discarded subsequent fresh audio.");
    for(LONG64 invalid:{LONG64(-1),LONG64(RingFrames+1),LONG64(INT64_MAX)}){auto h=native.header();InterlockedExchange64(&h->render.writePosition,invalid);InterlockedExchange64(&h->render.readPosition,0);Require(native.ReadRender(returned,1)==0,"Invalid native read counters accepted.");InterlockedExchange64(&h->capture.writePosition,invalid);InterlockedExchange64(&h->capture.readPosition,0);Require(native.WriteCapture(oldSamples,1)==0,"Invalid native write counters accepted.");}
    InterlockedExchange(&application.header()->engineState,1);native.SetError(99,"Boundary test fault");native.Close();Require(application.header()->engineState==1&&application.header()->nativeState==3,"A failed native close cleared the application reservation or fault.");
    std::cout<<"{\"test\":\"ipc-boundary-resume\",\"passed\":true}\n";
}
// A named, explicit verification transport. It never loads a driver or opens audio endpoints.
static void TestIpcEcho(const Options& o){Bridge bridge;std::string error;Require(o.capture==o.render&&o.capture>0,"Echo test requires matching channel counts.");Require(bridge.Open(o.map.c_str(),o.rate,o.capture,o.render,o.block,Role::Native,error),error);
    std::vector<float> buffer(uint64_t(o.block)*o.capture);HANDLE timer=CreateWaitableTimerExW(nullptr,nullptr,2,TIMER_ALL_ACCESS);if(!timer)timer=CreateWaitableTimerW(nullptr,FALSE,nullptr);Require(timer!=nullptr,"Cannot create verification timer.");
    LARGE_INTEGER frequency,start;QueryPerformanceFrequency(&frequency);QueryPerformanceCounter(&start);double next=double(start.QuadPart);InterlockedExchange(&bridge.header()->nativeState,2);
    while(bridge.header()->engineState&&!bridge.header()->resetRequested&&ProcessAlive(DWORD(bridge.header()->applicationProcessId))){bridge.ReadRender(buffer.data(),o.block);for(auto& sample:buffer)sample=-sample;bridge.WriteCapture(buffer.data(),o.block);InterlockedIncrement64(&bridge.header()->callbacks);InterlockedAdd64(&bridge.header()->processedFrames,o.block);next+=double(frequency.QuadPart)*o.block/o.rate;LARGE_INTEGER now;QueryPerformanceCounter(&now);InterlockedExchange64(&bridge.header()->heartbeatCounter,now.QuadPart);double delay=(next-now.QuadPart)*10000000./frequency.QuadPart;if(delay>0){LARGE_INTEGER due;due.QuadPart=-std::max<LONGLONG>(1,LONGLONG(delay));SetWaitableTimer(timer,&due,0,nullptr,nullptr,FALSE);WaitForSingleObject(timer,1000);}else if(-delay>1000000)next=double(now.QuadPart);}
    CancelWaitableTimer(timer);CloseHandle(timer);
}
static std::atomic<uint64_t> testCallbacks{0};static std::vector<ASIOBufferInfo>* testBuffers=nullptr;static uint32_t testChannels=0,testFrames=0;static std::atomic<bool> testInputSeen{false};
static float Pattern(uint32_t c){return float(c+1)/128.f;}
static void TestSwitch(ASIOInt32 index,ASIOBool){if(index<0||index>1)return;auto& buffers=*testBuffers;bool received=true;for(uint32_t c=0;c<testChannels;++c){auto in=static_cast<float*>(buffers[c].buffers[index]);auto out=static_cast<float*>(buffers[testChannels+c].buffers[index]);for(uint32_t f=0;f<testFrames;++f){if(in[f]!=Pattern(c))received=false;out[f]=-Pattern(c);}}if(received)testInputSeen=true;++testCallbacks;}
static ASIOTime* TestSwitchTime(ASIOTime* t,ASIOInt32 i,ASIOBool b){TestSwitch(i,b);return t;}
static void TestRate(ASIOSampleRate){}
static ASIOInt32 TestMessage(ASIOInt32 selector,ASIOInt32 value,void*,double*){if(selector==kAsioEngineVersion)return 2;if(selector==kAsioSupportsTimeInfo)return 1;if(selector==kAsioSelectorSupported)return value==kAsioSupportsTimeInfo||value==kAsioEngineVersion;return 0;}
static void VirtualTest(const std::wstring& file,uint32_t channels){Bridge bridge;std::string error;Require(bridge.Open(L"Local\\Auralis.VirtualAsio.v1",384000,channels,channels,256,Role::Application,error),error);InterlockedExchange(&bridge.header()->engineState,1);
    Driver driver;driver.Load(L"{718FA5D8-2F81-4CC4-968C-F5B4C180D77D}",file);ASIOInt32 in=0,out=0;Check(driver.value->getChannels(&in,&out),"virtual getChannels");Require(in==int(channels)&&out==int(channels),"Virtual ASIO channel count does not match IPC.");ASIOSampleRate rate=0;Check(driver.value->getSampleRate(&rate),"virtual getSampleRate");Require(rate==384000,"Virtual ASIO did not adopt 384 kHz.");
    std::vector<ASIOBufferInfo> buffers(channels*2);for(uint32_t c=0;c<channels*2;++c){buffers[c].isInput=c<channels;buffers[c].channelNum=c%channels;}ASIOCallbacks callbacks{TestSwitch,TestRate,TestMessage,TestSwitchTime};Check(driver.value->createBuffers(buffers.data(),ASIOInt32(buffers.size()),256,&callbacks),"virtual createBuffers");driver.buffers=true;
    testChannels=channels;testFrames=256;testBuffers=&buffers;testCallbacks=0;testInputSeen=false;std::vector<float> source(uint64_t(256)*channels),capture(source.size());for(uint32_t f=0;f<256;++f)for(uint32_t c=0;c<channels;++c)source[uint64_t(f)*channels+c]=Pattern(c);for(int n=0;n<16;++n)bridge.WriteRender(source.data(),256);
    Check(driver.value->start(),"virtual start");driver.started=true;bool outputSeen=false;uint64_t until=GetTickCount64()+2000;while(GetTickCount64()<until&&(!testInputSeen||!outputSeen||testCallbacks<20)){bridge.WriteRender(source.data(),256);uint32_t read=bridge.ReadCapture(capture.data(),256);if(read){bool match=true;for(uint32_t f=0;f<read;++f)for(uint32_t c=0;c<channels;++c)if(capture[uint64_t(f)*channels+c]!=-Pattern(c))match=false;if(match)outputSeen=true;}Sleep(1);}
    Check(driver.value->stop(),"virtual stop");driver.started=false;Require(testCallbacks>=20&&testInputSeen&&outputSeen,"Virtual ASIO full duplex callback/transport test failed.");ASIOSamples position{};ASIOTimeStamp stamp{};Check(driver.value->getSamplePosition(&position,&stamp),"virtual position");uint64_t frames=(uint64_t(position.hi)<<32)|position.lo;Require(frames>=(testCallbacks.load()-1)*256,"Virtual ASIO sample clock did not advance.");std::cout<<"{\"test\":\"virtual-full-duplex\",\"channelsEachDirection\":"<<channels<<",\"sampleRate\":384000,\"callbacks\":"<<testCallbacks<<",\"processedFrames\":"<<frames<<",\"passed\":true}\n";testBuffers=nullptr;
}
// The production hardware Processor is exercised through a real IASIO DLL, not
// a parallel test callback. Separate IPC mappings keep both SPSC directions valid.
static void ProcessorTest(const std::wstring& file,uint32_t channels){
    Options options;options.rate=96000;options.capture=channels;options.render=channels;options.block=256;
    options.map=L"Local\\Auralis.ProcessorTest."+std::to_wstring(GetCurrentProcessId());
    Bridge virtualApp,hostApp,hostNative;std::string error;
    Require(virtualApp.Open(L"Local\\Auralis.VirtualAsio.v1",options.rate,channels,channels,options.block,Role::Application,error),error);
    Require(hostApp.Open(options.map.c_str(),options.rate,channels,channels,options.block,Role::Application,error),error);
    Require(hostNative.Open(options.map.c_str(),options.rate,channels,channels,options.block,Role::Native,error),error);
    Driver driver;driver.Load(L"{718FA5D8-2F81-4CC4-968C-F5B4C180D77D}",file);
    Processor processor(driver,hostNative,options);
    InterlockedExchange(&hostApp.header()->engineState,1);InterlockedExchange(&virtualApp.header()->engineState,1);
    std::vector<float> positive(uint64_t(options.block)*channels),negative(positive.size()),captured(positive.size()),rendered(positive.size());
    for(uint32_t f=0;f<options.block;++f)for(uint32_t c=0;c<channels;++c){positive[uint64_t(f)*channels+c]=Pattern(c);negative[uint64_t(f)*channels+c]=-Pattern(c);}
    for(int n=0;n<16;++n){virtualApp.WriteRender(positive.data(),options.block);hostApp.WriteRender(negative.data(),options.block);}
    processor.Start(driver);bool capturedChannels[80]{},renderedChannels[80]{};
    uint64_t until=GetTickCount64()+1000;bool receivedAll=false;
    while(GetTickCount64()<until&&!receivedAll){
        virtualApp.WriteRender(positive.data(),options.block);hostApp.WriteRender(negative.data(),options.block);
        auto captureFrames=hostApp.ReadCapture(captured.data(),options.block),renderFrames=virtualApp.ReadCapture(rendered.data(),options.block);
        for(uint32_t f=0;f<captureFrames;++f)for(uint32_t c=0;c<channels;++c){auto sample=captured[uint64_t(f)*channels+c];Require(std::isfinite(sample)&&(sample==0||sample==Pattern(c)),"Production Processor decoded a wrong input channel/sample.");if(sample==Pattern(c))capturedChannels[c]=true;}
        for(uint32_t f=0;f<renderFrames;++f)for(uint32_t c=0;c<channels;++c){auto sample=rendered[uint64_t(f)*channels+c];Require(std::isfinite(sample)&&(sample==0||sample==-Pattern(c)),"Production Processor encoded a wrong output channel/sample.");if(sample==-Pattern(c))renderedChannels[c]=true;}
        receivedAll=hostNative.header()->callbacks>=20;for(uint32_t c=0;c<channels;++c)receivedAll=receivedAll&&capturedChannels[c]&&renderedChannels[c];
        Sleep(1);
    }
    processor.Stop(driver);auto callbacks=AtomicRead(&hostNative.header()->callbacks);Sleep(10);
    Require(receivedAll,"Production Processor did not transport every channel in both directions.");
    Require(AtomicRead(&hostNative.header()->callbacks)==callbacks,"Production Processor callbacks continued after stop.");
    Require(AtomicRead(&hostNative.header()->processedFrames)==callbacks*options.block,"Production Processor frame counters differ from actual callbacks.");
    std::cout<<"{\"test\":\"production-processor-virtual-backend\",\"channelsEachDirection\":"<<channels<<",\"sampleRate\":"<<options.rate<<",\"callbacks\":"<<callbacks<<",\"passed\":true}\n";
}
int wmain(int argc,wchar_t** argv){HRESULT apartment=CoInitializeEx(nullptr,COINIT_APARTMENTTHREADED);try{Require(SUCCEEDED(apartment),"Cannot initialize COM apartment.");Options o=Parse(argc,argv);if(o.command==L"--list")ListDrivers();else if(o.command==L"--test-ipc-echo")TestIpcEcho(o);else if(o.command==L"--self-test"){BridgeBoundaryTest();ConversionTest();std::cout<<"{\"test\":\"pcm-float-conversion\",\"formats\":18,\"passed\":true}\n";if(!o.virtualDll.empty()){VirtualTest(o.virtualDll,8);VirtualTest(o.virtualDll,80);ProcessorTest(o.virtualDll,8);ProcessorTest(o.virtualDll,80);}}else{Driver driver;driver.Load(o.clsid);if(o.command==L"--probe")Probe(driver);else if(o.command==L"--control-panel")Check(driver.value->controlPanel(),"controlPanel");else Run(driver,o);}CoUninitialize();return 0;}catch(const std::exception& e){std::cerr<<"{\"error\":"<<Json(e.what())<<"}\n";if(SUCCEEDED(apartment))CoUninitialize();return 1;}}

