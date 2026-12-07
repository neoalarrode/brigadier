using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.CompilerServices;
using System.Reflection.Emit;
using HarmonyLib;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller.Plugins;

namespace Emby.DvrHarmony
{
    public class Plugin : BasePlugin
    {
        public override string Name => "DVR por usuario (Harmony/en memoria)";
        public override string Description => "Nuestros parches DVR aplicados en memoria, sin tocar binarios";
    }

    public class EntryPoint : IServerEntryPoint
    {
        // Carpeta de trabajo del plugin: override con EMBY_DVR_HARMONY_DIR, si no la temporal del sistema.
        static readonly string WorkDir = ResolveWorkDir();
        static string ResolveWorkDir(){
            string d=null;
            try{ d=Environment.GetEnvironmentVariable("EMBY_DVR_HARMONY_DIR"); }catch{}
            if(string.IsNullOrEmpty(d)){ try{ d=Path.Combine(Path.GetTempPath(), "emby-dvr-harmony"); }catch{ d="/tmp/emby-dvr-harmony"; } }
            try{ Directory.CreateDirectory(d); }catch{}
            return d;
        }
        static readonly string LOG = Path.Combine(WorkDir, "dvr-harmony.log");
        static void L(string s){ try{ File.AppendAllText(LOG, DateTime.UtcNow.ToString("HH:mm:ss")+" "+s+"\n"); }catch{} }

        // Contexto de petición (equivalente a EmbyNoShare.DvrContext inyectado por el parcheador IL)
        static readonly AsyncLocal<string> Owner  = new AsyncLocal<string>();
        static readonly AsyncLocal<string> Actor  = new AsyncLocal<string>();
        static readonly AsyncLocal<string> Viewer = new AsyncLocal<string>();
        static readonly AsyncLocal<int>    Limit  = new AsyncLocal<int>();

        static EntryPoint()
        {
            AppDomain.CurrentDomain.AssemblyResolve += (s, args) =>
            {
                try { if (new AssemblyName(args.Name).Name == "0Harmony") {
                    var tmp=Path.Combine(WorkDir, "0Harmony.dll");
                    if(!File.Exists(tmp)) using(var st=typeof(EntryPoint).Assembly.GetManifestResourceStream("Emby.DvrHarmony.0Harmony.dll")) using(var fs=File.Create(tmp)){ st.CopyTo(fs);}
                    return Assembly.LoadFrom(tmp);
                } } catch {}
                return null;
            };
        }

        public void Run(){ try { Apply(); } catch(Exception e){ L("ERROR Run: "+e); } }

        static IEnumerable<Type> AllTypes()
        {
            foreach(var a in AppDomain.CurrentDomain.GetAssemblies())
            { Type[] ts; try{ ts=a.GetTypes(); }catch{ continue; } foreach(var t in ts) yield return t; }
        }
        static IEnumerable<MethodInfo> AllMethods(Func<Type,bool> typeFilter=null)
        {
            foreach(var t in AllTypes()){ if(typeFilter!=null && !typeFilter(t)) continue;
                MethodInfo[] ms; try{ ms=t.GetMethods(BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance|BindingFlags.Static);}catch{continue;}
                foreach(var m in ms) yield return m; }
        }
        static Type FindType(string name){ return AllTypes().FirstOrDefault(t=>t.Name==name); }
        static HarmonyMethod HM(string name)=> new HarmonyMethod(typeof(EntryPoint).GetMethod(name,BindingFlags.Static|BindingFlags.NonPublic));
        static MethodInfo MoveNextOf(Type declaring, string baseName){
            if(declaring==null) return null;
            foreach(var nt in declaring.GetNestedTypes(BindingFlags.Public|BindingFlags.NonPublic))
                if(nt.Name.IndexOf("<"+baseName+">",StringComparison.Ordinal)>=0){
                    var mn=nt.GetMethod("MoveNext", BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic);
                    if(mn!=null) return mn;
                }
            return null;
        }

        // ---- utilidades de reflexión ----
        static object GetUser(object service){
            for(var t=service.GetType(); t!=null; t=t.BaseType){
                var mi=t.GetMethod("GetUserForRequest", BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic, null, new[]{typeof(string),typeof(bool)}, null);
                if(mi!=null){ try{ return mi.Invoke(service, new object[]{null,true}); }catch{ return null; } }
            }
            return null;
        }
        static object FieldByTypeName(object inst, string typeName){
            for(var t=inst.GetType(); t!=null; t=t.BaseType)
                foreach(var f in t.GetFields(BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic))
                    if(f.FieldType.Name==typeName) return f.GetValue(inst);
            return null;
        }
        static object Invoke0(object inst, string method){
            var mi=inst.GetType().GetMethod(method, BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            return mi?.Invoke(inst, null);
        }
        static object FirstByTypeName(object[] args, string typeName)=> args.FirstOrDefault(a=>a!=null && a.GetType().Name==typeName);
        static object FieldByName(object inst, string name){ for(var t=inst.GetType(); t!=null; t=t.BaseType){ var f=t.GetField(name, BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic); if(f!=null) return f.GetValue(inst); } return null; }

        void Apply()
        {
            var h = new HarmonyLib.Harmony("dvr.inmem");
            int ok=0;

            // === parches DVR de listado (ya validados funcionalmente) ===
            foreach(var mi in AllMethods().Where(m=>m.Name=="GetItemsResult" && m.GetParameters().Length>=1 && m.GetParameters()[0].ParameterType.Name=="InternalItemsQuery" && m.ReturnType.Name=="QueryResult`1"))
            { try{ h.Patch(mi, postfix:HM("Post_Browse")); ok++; L("dvr-browse: "+mi.DeclaringType.Name);}catch(Exception e){L("dvr-browse FALLA "+e.Message);} }
            foreach(var mi in AllMethods().Where(m=>m.Name=="GetLatestItems" && m.GetParameters().Length>=1 && m.GetParameters()[0].ParameterType.Name=="LatestItemsQuery" && m.ReturnType.IsArray))
            { try{ h.Patch(mi, postfix:HM("Post_Latest")); ok++; L("dvr-latest: "+mi.DeclaringType.Name);}catch(Exception e){L("dvr-latest FALLA "+e.Message);} }
            foreach(var mi in AllMethods().Where(m=>m.Name=="GetNextUp" && m.GetParameters().Length>=2 && m.GetParameters()[0].ParameterType.Name=="NextUpQuery" && m.GetParameters()[1].ParameterType.Name=="User" && m.ReturnType.Name=="QueryResult`1"))
            { try{ h.Patch(mi, postfix:HM("Post_NextUp")); ok++; L("dvr-nextup: "+mi.DeclaringType.Name);}catch(Exception e){L("dvr-nextup FALLA "+e.Message);} }
            foreach(var mi in AllMethods().Where(m=>m.Name=="GetInternalRecordings" && m.GetParameters().Length>=1 && m.GetParameters()[0].ParameterType.Name=="InternalItemsQuery" && m.ReturnType.Name=="QueryResult`1"))
            { try{ h.Patch(mi, postfix:HM("Post_Recordings")); ok++; L("dvr-recordings: "+mi.DeclaringType.Name);}catch(Exception e){L("dvr-recordings FALLA "+e.Message);} }
            foreach(var mi in AllMethods().Where(m=>m.Name=="DeleteUser" && m.GetParameters().Length==1 && m.GetParameters()[0].ParameterType.Name=="User"))
            { try{ h.Patch(mi, prefix:HM("Pre_DeleteUser")); ok++; L("dvr-user-delete: "+mi.DeclaringType.Name);}catch(Exception e){L("dvr-user-delete FALLA "+e.Message);} }

            // === contexto de petición: prefijos en los manejadores de LiveTvService (por TIPO de parámetro) ===
            var svc = AllTypes().FirstOrDefault(t=>t.Name=="LiveTvService" && t.Namespace=="Emby.LiveTV.Api") ?? FindType("LiveTvService");
            if(svc!=null){
                void Ctx(string reqType, string hook){
                    foreach(var mi in svc.GetMethods(BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic)
                              .Where(m=>m.GetParameters().Length>=1 && m.GetParameters()[0].ParameterType.Name==reqType))
                    { try{ h.Patch(mi, prefix:HM(hook)); ok++; L("ctx "+reqType+" -> "+hook);}catch(Exception e){L("ctx "+reqType+" FALLA "+e.Message);} }
                }
                // dvr-owner + dvr-limit: Owner + Limit en crear timer / serie
                Ctx("CreateTimer","Ctx_OwnerLimit"); Ctx("CreateSeriesTimer","Ctx_OwnerLimit");
                // dvr-isolation: Actor en cancelar/editar; Viewer en listar
                Ctx("CancelTimer","Ctx_Actor"); Ctx("CancelSeriesTimer","Ctx_Actor");
                Ctx("UpdateTimer","Ctx_Actor"); Ctx("UpdateSeriesTimer","Ctx_Actor");
                Ctx("GetTimers","Ctx_Viewer"); Ctx("GetSeriesTimers","Ctx_Viewer");
            } else L("LiveTvService NO encontrado (¿LiveTV no cargado?)");

            var embyTv = FindType("EmbyTV");
            if(embyTv!=null){
                MethodInfo M(Func<MethodInfo,bool> f)=> embyTv.GetMethods(BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Static).FirstOrDefault(f);

                // dvr-owner: estampar antes de guardar (prefijo en TimerManager.Add) y en CreateSeriesTimer
                var tmType = FindType("TimerManager");
                var addMi = tmType?.GetMethod("Add", BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic);
                if(addMi!=null){ try{ h.Patch(addMi, prefix:HM("Pre_Add_Stamp")); ok++; L("dvr-owner stamp: TimerManager.Add");}catch(Exception e){L("dvr-owner Add FALLA "+e.Message);} }
                else L("TimerManager.Add NO encontrado");

                var createSeries = M(m=>m.Name=="CreateSeriesTimer" && !m.IsStatic && m.GetParameters().Length>=1 && m.GetParameters()[0].ParameterType.Name=="SeriesTimerInfo");
                if(createSeries!=null){ try{ h.Patch(createSeries, prefix:HM("Pre_SeriesStamp")); ok++; L("dvr-owner serie: CreateSeriesTimer");}catch(Exception e){L("dvr-owner serie FALLA "+e.Message);} }

                var cfs = M(m=>m.Name=="CreateTimerInfoForSeries" && m.GetParameters().Length>=1 && m.GetParameters()[0].ParameterType.Name=="SeriesTimerInfo");
                if(cfs!=null){ try{ h.Patch(cfs, postfix:HM("Post_SeriesCopyOwner")); ok++; L("dvr-owner cfs: CreateTimerInfoForSeries");}catch(Exception e){L("dvr-owner cfs FALLA "+e.Message);} }

                // PreserveOwner en UpdateExistingTimerWithNewMetadata y CopyProgramInfoToTimerInfo
                foreach(var name in new[]{"UpdateExistingTimerWithNewMetadata","CopyProgramInfoToTimerInfo"}){
                    var mi=M(m=>m.Name==name && m.GetParameters().Any(p=>p.ParameterType.Name=="TimerInfo"));
                    if(mi!=null){ try{ h.Patch(mi, prefix:HM("Pre_Preserve"), postfix:HM("Post_Preserve")); ok++; L("dvr-owner preserve: "+name);}catch(Exception e){L("dvr-owner preserve "+name+" FALLA "+e.Message);} }
                    else L("preserve: "+name+" NO encontrado");
                }

                // dvr-limit: CheckLimit en EmbyTV.CreateTimer(TimerInfo)
                var createTimer = M(m=>m.Name=="CreateTimer" && !m.IsStatic && m.GetParameters().Length==1 && m.GetParameters()[0].ParameterType.Name=="TimerInfo");
                if(createTimer!=null){ try{ h.Patch(createTimer, prefix:HM("Pre_CheckLimit")); ok++; L("dvr-limit: EmbyTV.CreateTimer");}catch(Exception e){L("dvr-limit FALLA "+e.Message);} }
                else L("EmbyTV.CreateTimer(TimerInfo) NO encontrado");

                // dvr-isolation: AssertOwner en CancelTimerInternal, UpdateGuard en UpdateTimerAsync
                var cancelInt = M(m=>m.Name=="CancelTimerInternal" && !m.IsStatic && m.GetParameters().Length>=2 && m.GetParameters()[1].ParameterType.Name=="TimerInfo");
                if(cancelInt!=null){ try{ h.Patch(cancelInt, prefix:HM("Pre_CancelAssert")); ok++; L("dvr-isolation cancel: CancelTimerInternal");}catch(Exception e){L("dvr-isolation cancel FALLA "+e.Message);} }
                else L("CancelTimerInternal NO encontrado");
                var updAsync = M(m=>m.Name=="UpdateTimerAsync" && !m.IsStatic && m.GetParameters().Length==1 && m.GetParameters()[0].ParameterType.Name=="TimerInfo");
                if(updAsync!=null){ try{ h.Patch(updAsync, prefix:HM("Pre_UpdateGuard")); ok++; L("dvr-isolation update: UpdateTimerAsync");}catch(Exception e){L("dvr-isolation update FALLA "+e.Message);} }
                else L("UpdateTimerAsync NO encontrado");

                // dvr-isolation: filtrar lista interna por viewer (postfijo en EmbyTV.GetTimers()/GetSeriesTimers())
                foreach(var name in new[]{"GetTimers","GetSeriesTimers"}){
                    var mi=M(m=>m.Name==name && !m.IsStatic && m.GetParameters().Length==0 && typeof(IEnumerable).IsAssignableFrom(m.ReturnType));
                    if(mi!=null){ try{ h.Patch(mi, postfix:HM("Post_FilterTimers")); ok++; L("dvr-isolation lista: EmbyTV."+name);}catch(Exception e){L("dvr-isolation lista "+name+" FALLA "+e.Message);} }
                    else L("EmbyTV."+name+"() 0-args NO encontrado");
                }

                // dvr-folder: transpiler en GetRecordingPath / GetDefaultRecordingPathForSeries
                foreach(var name in new[]{"GetRecordingPath","GetDefaultRecordingPathForSeries"}){
                    var mi=M(m=>m.Name==name && m.GetParameters().Any(p=>p.ParameterType.Name=="BaseItem"));
                    if(mi!=null){ try{ h.Patch(mi, transpiler:HM("Trans_Folder")); ok++; L("dvr-folder: EmbyTV."+name);}catch(Exception e){L("dvr-folder "+name+" FALLA "+e.Message);} }
                    else L("EmbyTV."+name+" NO encontrado");
                }
            } else L("EmbyTV NO encontrado (¿LiveTV no cargado?)");

            // === live-heartbeat: postfix en el ctor de LiveStream -> LatidoCode.Start(this) ===
            var liveStream = AllTypes().FirstOrDefault(t=>t.Name=="LiveStream" && t.Namespace=="Emby.LiveTV.TunerHosts") ?? FindType("LiveStream");
            if(liveStream!=null){
                var ctors=liveStream.GetConstructors(BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic);
                foreach(var c in ctors){ try{ h.Patch(c, postfix:HM("Post_Heartbeat")); ok++; L("live-heartbeat: LiveStream..ctor("+c.GetParameters().Length+")");}catch(Exception e){L("live-heartbeat FALLA "+e.Message);} }
            } else L("LiveStream NO encontrado");

            // === noshare (a): LiveStream.EnableStreamSharing -> false ===
            if(liveStream!=null){
                var g=liveStream.GetProperty("EnableStreamSharing", BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic)?.GetGetMethod(true);
                if(g!=null){ try{ h.Patch(g, postfix:HM("Post_NoShareSharing")); ok++; L("noshare(a): EnableStreamSharing");}catch(Exception e){L("noshare(a) FALLA "+e.Message);} }
                else L("EnableStreamSharing NO encontrado");
            }

            // === lang-aliases: FindLanguageInfosInternal(string) -> CultureDto[] (postfix reintenta con alias) ===
            var lm = AllTypes().FirstOrDefault(t=>t.Name=="LocalizationManager" && t.Namespace=="Emby.Server.Implementations.Localization") ?? FindType("LocalizationManager");
            if(lm!=null){
                var mi=lm.GetMethods(BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic)
                    .FirstOrDefault(m=>m.Name=="FindLanguageInfosInternal" && m.GetParameters().Length==1 && m.GetParameters()[0].ParameterType==typeof(string)
                        && m.ReturnType.IsArray && m.ReturnType.GetElementType().Name=="CultureDto");
                if(mi!=null){ try{ h.Patch(mi, postfix:HM("Post_LangAlias")); ok++; L("lang-aliases: "+mi.Name);}catch(Exception e){L("lang-aliases FALLA "+e.Message);} }
                else L("FindLanguageInfosInternal NO encontrado");
            } else L("LocalizationManager NO encontrado");

            // === xmltv-cache-cleanup: XmlTvProvider.ClearProgramCaches() en Emby.XmlTV y Emby.M3UTuner ===
            foreach(var prov in AllTypes().Where(t=>t.Name=="XmlTvProvider")){
                var mi=prov.GetMethod("ClearProgramCaches", BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic, null, Type.EmptyTypes, null);
                if(mi!=null){ try{ h.Patch(mi, postfix:HM("Post_XmlTvClear")); ok++; L("xmltv-cache-cleanup: "+prov.Namespace+".XmlTvProvider");}catch(Exception e){L("xmltv-cache-cleanup FALLA "+e.Message);} }
            }

            // === live-idle-close: postfix en SharedHttpPipelineSource.GetSegments()/OnSegmentCompleted() ===
            var pipe = AllTypes().FirstOrDefault(t=>t.Name=="SharedHttpPipelineSource" && t.Namespace=="Emby.LiveTV.TunerHosts") ?? FindType("SharedHttpPipelineSource");
            if(pipe!=null){
                var gs=pipe.GetMethod("GetSegments", BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic, null, Type.EmptyTypes, null);
                if(gs!=null){ try{ h.Patch(gs, postfix:HM("Post_GetSegments")); ok++; L("live-idle-close gs: GetSegments");}catch(Exception e){L("live-idle-close gs FALLA "+e.Message);} }
                var oc=pipe.GetMethods(BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic).FirstOrDefault(m=>m.Name=="OnSegmentCompleted" && m.GetParameters().Length==1);
                if(oc!=null){ try{ h.Patch(oc, postfix:HM("Post_OnSegment")); ok++; L("live-idle-close oc: OnSegmentCompleted");}catch(Exception e){L("live-idle-close oc FALLA "+e.Message);} }
            } else L("SharedHttpPipelineSource NO encontrado");

            // === live-audio-language-first: transpiler en MediaSourceManager.SetDefaultAudioStreamIndex ===
            var msm = AllTypes().FirstOrDefault(t=>t.IsClass && !t.IsAbstract && t.GetInterfaces().Any(i=>i.Name=="IMediaSourceManager"));
            if(msm!=null){
                var mi=msm.GetMethods(BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic)
                    .FirstOrDefault(m=>m.Name=="SetDefaultAudioStreamIndex" && m.GetParameters().Any(p=>p.ParameterType.Name=="MediaSourceInfo"));
                if(mi!=null){ try{ h.Patch(mi, transpiler:HM("Trans_AudioLangFirst")); ok++; L("live-audio-language-first: "+mi.Name);}catch(Exception e){L("live-audio-language-first FALLA "+e.Message);} }
                else L("SetDefaultAudioStreamIndex NO encontrado");
            } else L("MediaSourceManager NO encontrado");

            // === audio-description-last: transpiler en MediaStreamSelector.GetDefaultAudioStreamIndex ===
            var sel = AllTypes().FirstOrDefault(t=>t.Name=="MediaStreamSelector" && t.Namespace=="MediaBrowser.Model.Dlna") ?? FindType("MediaStreamSelector");
            if(sel!=null){
                var mi=sel.GetMethod("GetDefaultAudioStreamIndex", BindingFlags.Static|BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic);
                if(mi!=null){ try{ h.Patch(mi, transpiler:HM("Trans_AudioDescLast")); ok++; L("audio-description-last: "+mi.Name);}catch(Exception e){L("audio-description-last FALLA "+e.Message);} }
                else L("GetDefaultAudioStreamIndex NO encontrado");
            } else L("MediaStreamSelector NO encontrado");

            // === noshare (b): id de stream único en LiveTvManager.<GetChannelStream>.MoveNext ===
            var ltm = AllTypes().FirstOrDefault(t=>t.Name=="LiveTvManager" && t.Namespace=="Emby.LiveTV") ?? FindType("LiveTvManager");
            var mnChan = MoveNextOf(ltm, "GetChannelStream");
            if(mnChan!=null){ try{ h.Patch(mnChan, transpiler:HM("Trans_UniqueStreamId")); ok++; L("noshare(b): GetChannelStream.MoveNext");}catch(Exception e){L("noshare(b) FALLA "+e.Message);} }
            else L("GetChannelStream.MoveNext NO encontrado");

            // === live-open-server-audio: anular AudioStreamIndex en MediaInfoService.<OpenMediaSource>.MoveNext ===
            var mis = AllTypes().FirstOrDefault(t=>t.Name=="MediaInfoService" && t.Namespace=="Emby.Server.MediaEncoding.Api") ?? FindType("MediaInfoService");
            var mnOpen = MoveNextOf(mis, "OpenMediaSource");
            if(mnOpen!=null){ try{ h.Patch(mnOpen, transpiler:HM("Trans_NullAudio")); ok++; L("live-open-server-audio: OpenMediaSource.MoveNext");}catch(Exception e){L("live-open-server-audio FALLA "+e.Message);} }
            else L("OpenMediaSource.MoveNext NO encontrado");

            // === live-open-no-global-lock: neutralizar semáforo en MediaSourceManager.<OpenLiveStreamInternal2>.MoveNext ===
            var mnLock = MoveNextOf(msm, "OpenLiveStreamInternal2");
            if(mnLock!=null){ try{ h.Patch(mnLock, transpiler:HM("Trans_NoGlobalLock")); ok++; L("live-open-no-global-lock: OpenLiveStreamInternal2.MoveNext");}catch(Exception e){L("live-open-no-global-lock FALLA "+e.Message);} }
            else L("OpenLiveStreamInternal2.MoveNext NO encontrado");

            // === hls-holdback: transpiler en BaseHlsService.GetLivePlaylistText ===
            var bhls = AllTypes().FirstOrDefault(t=>t.Name=="BaseHlsService" && t.Namespace=="Emby.Server.MediaEncoding.Api.Hls") ?? FindType("BaseHlsService");
            if(bhls!=null){
                var mi=bhls.GetMethods(BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic)
                    .FirstOrDefault(m=>m.Name=="GetLivePlaylistText")
                  ?? bhls.GetMethods(BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic)
                    .FirstOrDefault(m=>!m.IsStatic && m.ReturnType==typeof(string) && m.GetParameters().Length==4
                        && m.GetParameters()[0].ParameterType.Name=="StreamState" && m.GetParameters()[1].ParameterType.Name=="TranscodingJob");
                if(mi!=null){ try{ h.Patch(mi, transpiler:HM("Trans_HoldBack")); ok++; L("hls-holdback: "+mi.Name);}catch(Exception e){L("hls-holdback FALLA "+e.Message);} }
                else L("GetLivePlaylistText NO encontrado");
            } else L("BaseHlsService NO encontrado");

            // hls-targetduration: Emby 4.11+ ya lo calcula nativo (Ceiling(segments.Max(i=>i.Duration)+1)); no requiere parche
            L("hls-targetduration: nativo en 4.11+ (no se porta)");

            // === live-reconnect-factor: prefix que escala el nº de reintentos en LimitingRetryHandler.Add(TimeSpan,int) ===
            var lrh = AllTypes().FirstOrDefault(t=>t.Name=="LimitingRetryHandler" && t.Namespace=="Emby.LiveTV.TunerHosts") ?? FindType("LimitingRetryHandler");
            if(lrh!=null){
                var mi=lrh.GetMethods(BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic)
                    .FirstOrDefault(m=>m.Name=="Add" && m.GetParameters().Length==2 && m.GetParameters()[1].ParameterType==typeof(int));
                if(mi!=null){ try{ h.Patch(mi, prefix:HM("Pre_ScaleRetries")); ok++; L("live-reconnect-factor: Add(TimeSpan,int)");}catch(Exception e){L("live-reconnect-factor FALLA "+e.Message);} }
                else L("LimitingRetryHandler.Add NO encontrado");
            } else L("LimitingRetryHandler NO encontrado");

            // === live-fast-open: transpiler en SharedHttpPipelineSource.<OpenInternal>.MoveNext ===
            var mnOpenInt = MoveNextOf(pipe, "OpenInternal");
            if(mnOpenInt!=null){ try{ h.Patch(mnOpenInt, transpiler:HM("Trans_FastOpen")); ok++; L("live-fast-open: OpenInternal.MoveNext");}catch(Exception e){L("live-fast-open FALLA "+e.Message);} }
            else L("OpenInternal.MoveNext NO encontrado");

            // === live-hls-window: transpiler en BaseHlsService.GetLivePlaylistText (ventana deslizante) ===
            if(bhls!=null){
                var mi=bhls.GetMethods(BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic)
                    .FirstOrDefault(m=>m.Name=="GetLivePlaylistText")
                  ?? bhls.GetMethods(BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic)
                    .FirstOrDefault(m=>!m.IsStatic && m.ReturnType==typeof(string) && m.GetParameters().Length==4 && m.GetParameters()[1].ParameterType.Name=="TranscodingJob");
                if(mi!=null){ try{ h.Patch(mi, transpiler:HM("Trans_HlsWindow")); ok++; L("live-hls-window: "+mi.Name);}catch(Exception e){L("live-hls-window FALLA "+e.Message);} }
            }

            // === live-subtitles-all: prefix en EncodingHelpers.GetEligibleSubtitleStreamIndexes ===
            var encHelpers = AllTypes().FirstOrDefault(t=>t.Name=="EncodingHelpers" && (t.Namespace=="Emby.Server.MediaEncoding.Encoder"||t.Namespace=="Emby.MediaEncoding.Encoder")) ?? FindType("EncodingHelpers");
            if(encHelpers!=null){
                var mi=encHelpers.GetMethods(BindingFlags.Static|BindingFlags.Public|BindingFlags.NonPublic)
                    .FirstOrDefault(m=>m.Name=="GetEligibleSubtitleStreamIndexes" && m.GetParameters().Length==2 && m.GetParameters()[1].ParameterType.Name=="MediaSourceInfo");
                if(mi!=null){ try{ h.Patch(mi, prefix:HM("Pre_SubsAll")); ok++; L("live-subtitles-all: GetEligibleSubtitleStreamIndexes");}catch(Exception e){L("live-subtitles-all FALLA "+e.Message);} }
                else L("GetEligibleSubtitleStreamIndexes NO encontrado");
            } else L("EncodingHelpers NO encontrado (puede estar en Emby.MediaEncoding.Logic)");

            // === live-subtitles-job: transpilers en BaseHlsService.<Get(GetLiveSubtitlePlaylist)>.MoveNext ===
            if(bhls!=null){
                MethodInfo mnSubs=null;
                foreach(var nt in bhls.GetNestedTypes(BindingFlags.Public|BindingFlags.NonPublic)){
                    if(nt.Name.IndexOf("<Get>",StringComparison.Ordinal)>=0 && nt.GetFields(BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic).Any(f=>f.FieldType.Name=="GetLiveSubtitlePlaylist")){
                        mnSubs=nt.GetMethod("MoveNext", BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic); break; }
                }
                if(mnSubs!=null){
                    try{ h.Patch(mnSubs, transpiler:HM("Trans_SubsJob")); ok++; L("live-subtitles-job: Get.MoveNext");}catch(Exception e){L("live-subtitles-job FALLA "+e.Message);}
                    try{ h.Patch(mnSubs, transpiler:HM("Trans_SubsHeaders")); ok++; L("live-subtitles-headers: Get.MoveNext");}catch(Exception e){L("live-subtitles-headers FALLA "+e.Message);}
                }
                else L("Get(GetLiveSubtitlePlaylist).MoveNext NO encontrado");
            }

            // === subtitles-ocr-keep-codec: transpiler en EncodingHelpers.SetStateSubtitleStreams ===
            if(encHelpers!=null){
                var mi=encHelpers.GetMethods(BindingFlags.Static|BindingFlags.Public|BindingFlags.NonPublic)
                    .FirstOrDefault(m=>m.Name=="SetStateSubtitleStreams");
                if(mi!=null){ try{ h.Patch(mi, transpiler:HM("Trans_OcrKeepCodec")); ok++; L("subtitles-ocr-keep-codec: SetStateSubtitleStreams");}catch(Exception e){L("subtitles-ocr-keep-codec FALLA "+e.Message);} }
                else L("SetStateSubtitleStreams NO encontrado");
            }

            // === dvb-subtitle-language: transpiler en ProbeResultNormalizer.GetMediaStream ===
            var prn = AllTypes().FirstOrDefault(t=>t.Name=="ProbeResultNormalizer" && t.Namespace=="Emby.Server.MediaEncoding.Probing") ?? FindType("ProbeResultNormalizer");
            if(prn!=null){
                var mi=prn.GetMethods(BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic)
                    .FirstOrDefault(m=>m.Name=="GetMediaStream" && m.GetParameters().Length==3 && m.GetParameters()[1].ParameterType.Name=="ProbeStream");
                if(mi!=null){ try{ h.Patch(mi, transpiler:HM("Trans_DvbLang")); ok++; L("dvb-subtitle-language: GetMediaStream");}catch(Exception e){L("dvb-subtitle-language FALLA "+e.Message);} }
                else L("GetMediaStream(ProbeStream) NO encontrado");
            } else L("ProbeResultNormalizer NO encontrado");

            // === ocr-clean-input: transpiler en SubtitlePipelineBuilderDefault (método con new graphicsub2text) ===
            var spb = AllTypes().FirstOrDefault(t=>t.Name=="SubtitlePipelineBuilderDefault") ?? FindType("SubtitlePipelineBuilderDefault");
            if(spb!=null){
                MethodInfo target=null;
                foreach(var m in spb.GetMethods(BindingFlags.Instance|BindingFlags.Static|BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.DeclaredOnly)){
                    if(m.IsAbstract||!m.HasMethodBody()) continue;
                    try{ var body=PatchProcessor.GetOriginalInstructions(m);
                        if(body.Any(c=>c.opcode==OpCodes.Newobj && c.operand is ConstructorInfo ci && ci.DeclaringType!=null && ci.DeclaringType.Name=="graphicsub2text")){ target=m; break; }
                    }catch{}
                }
                if(target!=null){ try{ h.Patch(target, transpiler:HM("Trans_OcrClean")); ok++; L("ocr-clean-input: "+target.Name);}catch(Exception e){L("ocr-clean-input FALLA "+e.Message);} }
                else L("método con graphicsub2text NO encontrado");
            } else L("SubtitlePipelineBuilderDefault NO encontrado");

            // === live-subtitles-list + live-subtitles-nowait: reemplazo del stub Get(GetLiveSubtitlePlaylist) ===
            if(bhls!=null){
                var stub=bhls.GetMethods(BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic)
                    .FirstOrDefault(m=>m.Name=="Get" && m.GetParameters().Length==1 && m.GetParameters()[0].ParameterType.Name=="GetLiveSubtitlePlaylist");
                MethodInfo mnSubs2=null;
                foreach(var nt in bhls.GetNestedTypes(BindingFlags.Public|BindingFlags.NonPublic))
                    if(nt.Name.IndexOf("<Get>",StringComparison.Ordinal)>=0 && nt.GetFields(BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic).Any(f=>f.FieldType.Name=="GetLiveSubtitlePlaylist")){
                        mnSubs2=nt.GetMethod("MoveNext", BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic); break; }
                bool harvested = (stub!=null && mnSubs2!=null) && HarvestSubsRefs(mnSubs2, bhls);
                if(stub!=null && mnSubs2!=null && harvested){
                    try{ h.Patch(stub, transpiler:HM("Trans_SubsStub")); ok++; L("live-subtitles-list + nowait: Get(GetLiveSubtitlePlaylist) reemplazado");}catch(Exception e){L("live-subtitles-list/nowait FALLA "+e.Message);}
                } else L("live-subtitles-list/nowait: stub="+(stub!=null)+" mn="+(mnSubs2!=null)+" harvest="+harvested
                    +" [GetResult="+(_mGetResult!=null)+" AsSpan="+(_mAsSpan!=null)+" Mime="+(_mGetMime!=null)+" IgnoreCase="+(_mIgnoreCase!=null)+" Rf="+(_mGetRf!=null)+" Req="+(_mGetReq!=null)+" FromResult="+(_mFromResult!=null)+" Dict="+(_cDict!=null)+"]");
            }

            L("TOTAL hooks aplicados: "+ok);
        }

        // ===== listado (validado) =====
        static void Post_Browse(object __instance, object[] __args, ref object __result){
            try{ var q=__args[0]; var u=q?.GetType().GetProperty("User")?.GetValue(q); __result=EmbyNoShare.DvrCode.FilterBrowse(__result,u,__instance); }catch(Exception e){L("ERR browse "+e.Message);} }
        static void Post_Latest(object __instance, object[] __args, ref object __result){
            try{ var q=__args[0]; long uid=0; var p=q?.GetType().GetProperty("UserId"); if(p!=null){ var v=p.GetValue(q); if(v is long lv) uid=lv; } __result=EmbyNoShare.DvrCode.FilterLatest(__result,uid,__instance); }catch(Exception e){L("ERR latest "+e.Message);} }
        static void Post_NextUp(object __instance, object[] __args, ref object __result){
            try{ var u=__args[1]; __result=EmbyNoShare.DvrCode.FilterBrowse(__result,u,__instance); }catch(Exception e){L("ERR nextup "+e.Message);} }
        static void Post_Recordings(object __instance, object[] __args, ref object __result){
            try{ var q=__args[0]; var u=q?.GetType().GetProperty("User")?.GetValue(q); __result=EmbyNoShare.DvrCode.FilterRecordings(__result,u,__instance); }catch(Exception e){L("ERR rec "+e.Message);} }
        static void Pre_DeleteUser(object __instance, object[] __args){
            try{ EmbyNoShare.DvrCode.OnUserDeleted(__instance,__args[0]); }catch(Exception e){L("ERR del "+e.Message);} }

        // ===== contexto =====
        static void Ctx_OwnerLimit(object __instance){ try{ var u=GetUser(__instance); Owner.Value=EmbyNoShare.DvrCode.GetUserId(u); Limit.Value=EmbyNoShare.DvrCode.SimultaneousLimit(u); L("ctx owner="+Owner.Value+" limit="+Limit.Value); }catch(Exception e){L("ERR ctxOL "+e.Message);} }
        static void Ctx_Actor(object __instance){ try{ var u=GetUser(__instance); Actor.Value=EmbyNoShare.DvrCode.GetActorId(u); L("ctx actor="+Actor.Value); }catch(Exception e){L("ERR ctxA "+e.Message);} }
        static void Ctx_Viewer(object __instance){ try{ var u=GetUser(__instance); Viewer.Value=EmbyNoShare.DvrCode.GetActorId(u); L("ctx viewer="+Viewer.Value); }catch(Exception e){L("ERR ctxV "+e.Message);} }

        // ===== dvr-owner =====
        static void Pre_Add_Stamp(object[] __args){ try{ EmbyNoShare.DvrCode.SetOwnerFresh(__args[0], Owner.Value); }catch(Exception e){L("ERR add "+e.Message);} }
        static void Pre_SeriesStamp(object[] __args){ try{ EmbyNoShare.DvrCode.SetOwnerFresh(__args[0], Owner.Value); }catch(Exception e){L("ERR serStamp "+e.Message);} }
        static void Post_SeriesCopyOwner(object[] __args, ref object __result){ try{ EmbyNoShare.DvrCode.CopyOwner(__result, __args[0]); }catch(Exception e){L("ERR cfs "+e.Message);} }
        static void Pre_Preserve(object[] __args, out string __state){ __state=null; try{ var t=FirstByTypeName(__args,"TimerInfo"); __state=EmbyNoShare.DvrCode.GetOwnerId(t); }catch(Exception e){L("ERR preP "+e.Message);} }
        static void Post_Preserve(object[] __args, string __state){ try{ var t=FirstByTypeName(__args,"TimerInfo"); EmbyNoShare.DvrCode.SetOwnerFresh(t, EmbyNoShare.DvrCode.PickOwner(__state, Owner.Value)); }catch(Exception e){L("ERR postP "+e.Message);} }

        // ===== dvr-limit =====
        static void Pre_CheckLimit(object __instance, object[] __args){ try{ var tp=FieldByTypeName(__instance,"TimerManager"); var all=tp!=null?Invoke0(tp,"GetAll"):null; EmbyNoShare.DvrCode.CheckLimit(all as IEnumerable, __args[0], Owner.Value, Limit.Value); }catch(System.Reflection.TargetInvocationException tie){ throw tie.InnerException ?? tie; }catch(InvalidOperationException){ throw; }catch(Exception e){L("ERR limit "+e.Message);} }

        // ===== dvr-isolation =====
        static void Pre_CancelAssert(object[] __args){ EmbyNoShare.DvrCode.AssertOwner(__args[1], Actor.Value); }
        static void Pre_UpdateGuard(object __instance, object[] __args){ try{ var timer=__args[0]; var tp=FieldByTypeName(__instance,"TimerManager"); object existing=null; if(tp!=null){ var id=timer?.GetType().GetProperty("Id")?.GetValue(timer); var gm=tp.GetType().GetMethod("GetTimer",new[]{typeof(string)}); existing=gm?.Invoke(tp,new object[]{id}); } EmbyNoShare.DvrCode.UpdateGuard(existing, timer, Actor.Value); }catch(System.Reflection.TargetInvocationException tie){ throw tie.InnerException ?? tie; }catch(Exception e){L("ERR guard "+e.Message);} }
        static void Post_FilterTimers(ref object __result){ try{ if(Viewer.Value==null || __result==null) return; var copy=Materialize(__result); EmbyNoShare.DvrCode.RemoveNotOwned(copy, Viewer.Value); __result=copy; }catch(Exception e){L("ERR filt "+e.Message);} }
        static object Materialize(object en){
            Type el=typeof(object);
            foreach(var it in en.GetType().GetInterfaces()) if(it.IsGenericType && it.GetGenericTypeDefinition()==typeof(IEnumerable<>)){ el=it.GetGenericArguments()[0]; break; }
            var list=(IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(el));
            foreach(var x in (IEnumerable)en) list.Add(x);
            return list;
        }

        // ===== dvr-folder (transpiler) =====
        static bool IsLdarg(CodeInstruction ci, int idx){
            var op=ci.opcode;
            if(op==OpCodes.Ldarg_0) return idx==0;
            if(op==OpCodes.Ldarg_1) return idx==1;
            if(op==OpCodes.Ldarg_2) return idx==2;
            if(op==OpCodes.Ldarg_3) return idx==3;
            if(op==OpCodes.Ldarg||op==OpCodes.Ldarg_S){ try{ if(ci.operand is ParameterInfo pi) return pi.Position + 1 == idx; return Convert.ToInt32(ci.operand)==idx; }catch{return false;} }
            return false;
        }
        static bool IsStloc(CodeInstruction ci){ var op=ci.opcode; return op==OpCodes.Stloc||op==OpCodes.Stloc_S||op==OpCodes.Stloc_0||op==OpCodes.Stloc_1||op==OpCodes.Stloc_2||op==OpCodes.Stloc_3; }
        static IEnumerable<CodeInstruction> Trans_Folder(IEnumerable<CodeInstruction> instrs, MethodBase __originalMethod){
            var code=instrs.ToList();
            var ps=__originalMethod.GetParameters();
            int baseOff = __originalMethod.IsStatic?0:1;
            int parentArg = Array.FindIndex(ps,p=>p.ParameterType.Name=="BaseItem") + baseOff;
            int timerIdx = Array.FindIndex(ps,p=>p.ParameterType.Name=="TimerInfo"||p.ParameterType.Name=="BaseTimerInfo");
            int timerArg = timerIdx<0?-1:timerIdx+baseOff;
            var userBase = typeof(EmbyNoShare.DvrCode).GetMethod("UserBase", new[]{typeof(string), typeof(object)});
            if(timerArg<0 || userBase==null){ L("Trans_Folder: args no resueltos (parent="+parentArg+" timer="+timerArg+")"); return code; }
            for(int i=1;i<code.Count-1;i++){
                var ci=code[i];
                bool isGetPath = (ci.opcode==OpCodes.Callvirt||ci.opcode==OpCodes.Call) && ci.operand is MethodInfo mi && mi.Name=="get_Path";
                if(isGetPath && IsLdarg(code[i-1], parentArg) && IsStloc(code[i+1])){
                    code.Insert(i+1, new CodeInstruction(OpCodes.Ldarg, timerArg));
                    code.Insert(i+2, new CodeInstruction(OpCodes.Call, userBase));
                    L("Trans_Folder: insertado UserBase en "+__originalMethod.Name);
                    break;
                }
            }
            return code;
        }

        // ===== live-heartbeat =====
        static void Post_Heartbeat(object __instance){ try{ EmbyNoShare.LatidoCode.Start(__instance); }catch(Exception e){L("ERR latido "+e.Message);} }

        // ===== noshare (a) =====
        static void Post_NoShareSharing(ref bool __result){ __result=false; }

        // ===== lang-aliases =====
        static string ResolveLanguageAlias(string language){
            if(language==null) return null;
            string list=Environment.GetEnvironmentVariable("EMBY_LANG_ALIASES");
            if(string.IsNullOrEmpty(list)) list="esp=spa,cas=spa,castellano=spa,espanol=spa,español=spa,castilian=spa";
            string hay=","+list.Replace(" ","")+",";
            string key=","+language+"=";
            int p=hay.IndexOf(key, StringComparison.OrdinalIgnoreCase);
            if(p<0) return null;
            int start=p+key.Length;
            int end=hay.IndexOf(',', start);
            return hay.Substring(start, end-start);
        }
        static void Post_LangAlias(object __instance, object[] __args, ref object __result){
            try{
                if(__result is Array arr0 && arr0.Length>0) return;
                var target=ResolveLanguageAlias(__args[0] as string);
                if(target==null) return;
                // _languageDictionary.TryGetValue(target, out value)
                object dict=null;
                for(var t=__instance.GetType(); t!=null && dict==null; t=t.BaseType)
                    foreach(var f in t.GetFields(BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic)){
                        var n=f.FieldType.Name; if(n.StartsWith("Dictionary`2")||n.StartsWith("ConcurrentDictionary`2")){ dict=f.GetValue(__instance); break; } }
                if(dict==null) return;
                var tg=dict.GetType().GetMethod("TryGetValue");
                var pars=new object[]{target,null};
                if(tg!=null && (bool)tg.Invoke(dict,pars) && pars[1]!=null) __result=pars[1];
            }catch(Exception e){L("ERR langalias "+e.Message);}
        }

        // ===== xmltv-cache-cleanup =====
        static void Post_XmlTvClear(object __instance){
            try{
                var folder = __instance.GetType().GetProperty("CachePathFolderName", BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic)?.GetValue(__instance) as string;
                if(string.IsNullOrEmpty(folder)) return;
                var config=FieldByName(__instance,"_config"); var fs=FieldByName(__instance,"_fileSystem");
                if(config==null||fs==null) return;
                var appPaths=config.GetType().GetProperty("ApplicationPaths")?.GetValue(config) ?? Invoke0(config,"get_ApplicationPaths");
                var cachePath=appPaths?.GetType().GetProperty("CachePath")?.GetValue(appPaths) as string;
                if(string.IsNullOrEmpty(cachePath)) return;
                var combined=Path.Combine(cachePath, folder);
                var del=fs.GetType().GetMethod("DeleteDirectory", new[]{typeof(string),typeof(bool)});
                del?.Invoke(fs, new object[]{combined, true});
                L("xmltv-cache-cleanup: borrado "+combined);
            }catch(Exception e){L("ERR xmltvclear "+e.Message);}
        }

        // ===== live-idle-close (campo añadido -> ConditionalWeakTable) =====
        static readonly ConditionalWeakTable<object, long[]> _lastRead = new ConditionalWeakTable<object, long[]>();
        static void Post_GetSegments(object __instance){ try{ _lastRead.GetValue(__instance, _=>new long[1])[0]=Environment.TickCount64; }catch{} }
        static void Post_OnSegment(object __instance){ try{ CheckIdle(__instance); }catch(Exception e){L("ERR idle "+e.Message);} }
        static void CheckIdle(object pipe){
            long now=Environment.TickCount64;
            var box=_lastRead.GetValue(pipe, _=>new long[1]);
            if(box[0]==0){ box[0]=now; return; }
            string s=Environment.GetEnvironmentVariable("EMBY_LIVE_IDLE_MINUTES"); if(string.IsNullOrEmpty(s)) s="20";
            if(!int.TryParse(s, out int m) || m<=0) return;
            if(now-box[0] < (long)m*60000) return;
            var ms=Prop(pipe,"MediaSource"); var id=ms==null?null:Prop(ms,"LiveStreamId") as string;
            if(id==null) return;
            box[0]=now;
            // BaseItem.MediaSourceManager (estático) . CloseLiveStream(id, "EmbyNoShare-idle")
            var baseItem=FindType("BaseItem");
            var msm=baseItem?.GetProperty("MediaSourceManager", BindingFlags.Static|BindingFlags.Public|BindingFlags.NonPublic)?.GetValue(null);
            if(msm==null) return;
            var consumers=FieldByName(pipe,"Consumers");
            var close=msm.GetType().GetMethod("CloseLiveStream", new[]{typeof(string),typeof(string)}) ?? msm.GetType().GetMethod("CloseLiveStream");
            Task.Run(()=>{ try{ if(consumers!=null) Invoke0(consumers,"Clear"); close?.Invoke(msm, new object[]{id,"EmbyNoShare-idle"}); }catch(Exception e){L("ERR closeidle "+e.Message);} });
            L("live-idle-close: cerrando stream "+id+" tras "+m+" min");
        }
        static object Prop(object inst, string name){ try{ for(var t=inst.GetType(); t!=null; t=t.BaseType){ var p=t.GetProperty(name, BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic); if(p!=null) return p.GetValue(inst); } }catch{} return null; }

        // ===== live-audio-language-first (transpiler) =====
        static IEnumerable<CodeInstruction> Trans_AudioLangFirst(IEnumerable<CodeInstruction> ins, MethodBase __om){
            var code=ins.ToList();
            var ps=__om.GetParameters(); int off=__om.IsStatic?0:1;
            int si=Array.FindIndex(ps,p=>p.ParameterType.Name=="MediaSourceInfo"); if(si<0){ L("AudioLangFirst: sin MediaSourceInfo"); return code; }
            int srcArg=si+off;
            var getInf=ps[si].ParameterType.GetProperty("IsInfiniteStream")?.GetGetMethod();
            if(getInf==null){ L("AudioLangFirst: sin IsInfiniteStream"); return code; }
            for(int i=0;i<code.Count;i++){
                if((code[i].opcode==OpCodes.Callvirt||code[i].opcode==OpCodes.Call) && code[i].operand is MethodInfo m && m.Name=="get_PlayDefaultAudioTrack"){
                    code.InsertRange(i+1, new[]{
                        new CodeInstruction(OpCodes.Ldarg, srcArg),
                        new CodeInstruction(OpCodes.Callvirt, getInf),
                        new CodeInstruction(OpCodes.Ldc_I4_0),
                        new CodeInstruction(OpCodes.Ceq),
                        new CodeInstruction(OpCodes.And),
                    });
                    L("Trans_AudioLangFirst insertado"); break;
                }
            }
            return code;
        }

        // ===== audio-description-last (transpiler + helper C#) =====
        static object AudioDescriptionLast(object streamsObj){
            try{
                var list=streamsObj as IList; if(list==null) return streamsObj;
                string langs=Environment.GetEnvironmentVariable("EMBY_AUDIO_DESC_LANGS"); if(string.IsNullOrEmpty(langs)) langs="ads,qad";
                string hay=","+langs+",";
                var normal=new List<object>(); var ad=new List<object>();
                foreach(var m in list){
                    bool isAd=false;
                    var lang=Prop(m,"Language") as string;
                    if(lang!=null && hay.IndexOf(","+lang+",", StringComparison.OrdinalIgnoreCase)>=0) isAd=true;
                    if(!isAd){ var title=Prop(m,"Title") as string; if(title!=null && (title.IndexOf("audiodescrip",StringComparison.OrdinalIgnoreCase)>=0 || title.IndexOf("audio descrip",StringComparison.OrdinalIgnoreCase)>=0)) isAd=true; }
                    (isAd?ad:normal).Add(m);
                }
                if(ad.Count==0) return streamsObj;
                list.Clear(); foreach(var x in normal) list.Add(x); foreach(var x in ad) list.Add(x);
                return list;
            }catch(Exception e){ L("ERR adlast "+e.Message); return streamsObj; }
        }
        static IEnumerable<CodeInstruction> Trans_AudioDescLast(IEnumerable<CodeInstruction> ins, MethodBase __om){
            var code=ins.ToList();
            var ps=__om.GetParameters(); int off=__om.IsStatic?0:1;
            int si=Array.FindIndex(ps,p=>p.ParameterType.Name=="List`1"); if(si<0) si=Array.FindIndex(ps,p=>p.Name=="streams");
            if(si<0){ L("AudioDescLast: sin streams"); return code; }
            int streamsArg=si+off; var streamsType=ps[si].ParameterType;
            var helper=typeof(EntryPoint).GetMethod("AudioDescriptionLast", BindingFlags.Static|BindingFlags.NonPublic);
            for(int i=0;i<code.Count-1;i++){
                if((code[i].opcode==OpCodes.Callvirt||code[i].opcode==OpCodes.Call) && code[i].operand is MethodInfo m && m.Name=="GetSortedAudioStreams"){
                    int ins_at=i+2; // tras el starg streams
                    code.InsertRange(ins_at, new[]{
                        new CodeInstruction(OpCodes.Ldarg, streamsArg),
                        new CodeInstruction(OpCodes.Call, helper),
                        new CodeInstruction(OpCodes.Castclass, streamsType),
                        new CodeInstruction(OpCodes.Starg, streamsArg),
                    });
                    L("Trans_AudioDescLast insertado"); break;
                }
            }
            return code;
        }

        // ===== noshare (b) =====
        static string UniqueStreamId(string s)=> s + "_" + Guid.NewGuid().ToString("N");
        static IEnumerable<CodeInstruction> Trans_UniqueStreamId(IEnumerable<CodeInstruction> ins){
            var code=ins.ToList();
            var helper=typeof(EntryPoint).GetMethod("UniqueStreamId", BindingFlags.Static|BindingFlags.NonPublic);
            for(int i=0;i<code.Count-1;i++){
                if(code[i].opcode==OpCodes.Call && code[i].operand is MethodInfo m && m.Name=="Concat" && m.GetParameters().Length==2
                   && (code[i+1].opcode==OpCodes.Callvirt||code[i+1].opcode==OpCodes.Call) && code[i+1].operand is MethodInfo s && s.Name=="set_LiveStreamId"){
                    code.Insert(i+1, new CodeInstruction(OpCodes.Call, helper));
                    L("Trans_UniqueStreamId insertado"); break;
                }
            }
            return code;
        }

        // ===== live-open-server-audio =====
        static int? NullAudioIndex(int? x)=> null;
        static IEnumerable<CodeInstruction> Trans_NullAudio(IEnumerable<CodeInstruction> ins){
            var code=ins.ToList();
            var helper=typeof(EntryPoint).GetMethod("NullAudioIndex", BindingFlags.Static|BindingFlags.NonPublic);
            for(int i=0;i<code.Count;i++){
                if((code[i].opcode==OpCodes.Callvirt||code[i].opcode==OpCodes.Call) && code[i].operand is MethodInfo m && m.Name=="get_AudioStreamIndex" && m.DeclaringType!=null && m.DeclaringType.Name=="LiveStreamRequest"){
                    code.Insert(i+1, new CodeInstruction(OpCodes.Call, helper));
                    L("Trans_NullAudio insertado"); break;
                }
            }
            return code;
        }

        // ===== live-open-no-global-lock =====
        static IEnumerable<CodeInstruction> Trans_NoGlobalLock(IEnumerable<CodeInstruction> ins){
            var code=ins.ToList();
            var completed=typeof(Task).GetProperty("CompletedTask").GetGetMethod();
            bool w=false,r=false;
            for(int i=0;i<code.Count;i++){
                var ci=code[i];
                if(!w && (ci.opcode==OpCodes.Callvirt||ci.opcode==OpCodes.Call) && ci.operand is MethodInfo m && m.Name=="WaitAsync" && m.DeclaringType!=null && m.DeclaringType.Name=="SemaphoreSlim"){
                    ci.opcode=OpCodes.Pop; ci.operand=null;
                    code.InsertRange(i+1, new[]{ new CodeInstruction(OpCodes.Pop), new CodeInstruction(OpCodes.Call, completed) });
                    w=true; L("Trans_NoGlobalLock: WaitAsync neutralizado"); continue;
                }
                if(!r && (ci.opcode==OpCodes.Callvirt||ci.opcode==OpCodes.Call) && ci.operand is MethodInfo m2 && m2.Name=="Release" && m2.DeclaringType!=null && m2.DeclaringType.Name=="SemaphoreSlim" && m2.GetParameters().Length==0){
                    ci.opcode=OpCodes.Pop; ci.operand=null;
                    code.Insert(i+1, new CodeInstruction(OpCodes.Ldc_I4_0));
                    r=true; L("Trans_NoGlobalLock: Release neutralizado");
                }
            }
            if(!w) L("Trans_NoGlobalLock: WaitAsync NO hallado");
            return code;
        }

        // ===== hls-holdback =====
        static MethodInfo FindGetter(Type t, string prop){ for(; t!=null; t=t.BaseType){ var p=t.GetProperty(prop, BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic); if(p!=null) return p.GetGetMethod(true); } return null; }
        static string GetLiveHoldBackTags(string userAgent){
            if(userAgent==null) return null;
            string s=Environment.GetEnvironmentVariable("EMBY_HLS_HOLDBACK"); if(string.IsNullOrEmpty(s)) s="30";
            if(!int.TryParse(s, out int n) || n<=0) return null;
            s=n.ToString();
            string ua=Environment.GetEnvironmentVariable("EMBY_HLS_HOLDBACK_UA"); if(string.IsNullOrEmpty(ua)) ua="Kepler";
            if(userAgent.IndexOf(ua, StringComparison.OrdinalIgnoreCase)<0) return null;
            return "#EXT-X-START:TIME-OFFSET=-"+s+"\n#EXT-X-SERVER-CONTROL:HOLD-BACK="+s;
        }
        static void AppendHoldBack(object sb, string userAgent){
            try{ var tags=GetLiveHoldBackTags(userAgent); if(tags==null||sb==null) return;
                var al=sb.GetType().GetMethod("AppendLine", new[]{typeof(string)}); al?.Invoke(sb, new object[]{tags}); }catch(Exception e){L("ERR holdback "+e.Message);}
        }
        static IEnumerable<CodeInstruction> Trans_HoldBack(IEnumerable<CodeInstruction> ins, MethodBase __om){
            var code=ins.ToList();
            var ps=__om.GetParameters(); int off=__om.IsStatic?0:1;
            int si=Array.FindIndex(ps,p=>p.ParameterType.Name=="StreamState"); if(si<0){ L("HoldBack: sin StreamState"); return code; }
            int stateArg=si+off;
            var getUa=FindGetter(ps[si].ParameterType, "UserAgent"); if(getUa==null){ L("HoldBack: sin UserAgent"); return code; }
            var helper=typeof(EntryPoint).GetMethod("AppendHoldBack", BindingFlags.Static|BindingFlags.NonPublic);
            int idx=code.FindIndex(c=>c.opcode==OpCodes.Ldstr && (c.operand as string)=="#EXT-X-TARGETDURATION:");
            if(idx<1){ L("HoldBack: sin TARGETDURATION"); return code; }
            var sbLoad=code[idx-1];
            int ai=-1; for(int i=idx;i<code.Count;i++){ if((code[i].opcode==OpCodes.Callvirt||code[i].opcode==OpCodes.Call) && code[i].operand is MethodInfo m && m.Name=="AppendLine"){ ai=i; break; } }
            if(ai<0){ L("HoldBack: sin AppendLine"); return code; }
            int insAt=(ai+1<code.Count && code[ai+1].opcode==OpCodes.Pop)?ai+2:ai+1;
            code.InsertRange(insAt, new[]{
                new CodeInstruction(sbLoad.opcode, sbLoad.operand),
                new CodeInstruction(OpCodes.Ldarg, stateArg),
                new CodeInstruction(OpCodes.Callvirt, getUa),
                new CodeInstruction(OpCodes.Call, helper),
            });
            L("Trans_HoldBack insertado");
            return code;
        }

        // ===== live-reconnect-factor =====
        static int ScaleRetries(int n){
            string s=Environment.GetEnvironmentVariable("EMBY_LIVE_RECONNECT_FACTOR"); if(string.IsNullOrEmpty(s)) s="5";
            if(!int.TryParse(s, out int f) || f<1 || f>1000) return n;
            return n*f;
        }
        static void Pre_ScaleRetries(ref int __1){ try{ __1=ScaleRetries(__1); }catch(Exception e){L("ERR scale "+e.Message);} }

        // ===== live-fast-open =====
        static int EnvIntVal(string var, int byDefault, int original, int min, int max){
            string s=Environment.GetEnvironmentVariable(var); if(string.IsNullOrEmpty(s)) return byDefault;
            if(!int.TryParse(s, out int v)) return original;
            if(v<min||v>max) return original; return v;
        }
        static int SegSeconds()=> EnvIntVal("EMBY_LIVE_SEGMENT_SECONDS",1,3,1,10);
        static int OpenSegments()=> EnvIntVal("EMBY_LIVE_OPEN_SEGMENTS",1,2,1,10);
        static IEnumerable<CodeInstruction> Trans_FastOpen(IEnumerable<CodeInstruction> ins){
            var code=ins.ToList();
            var segS=typeof(EntryPoint).GetMethod("SegSeconds", BindingFlags.Static|BindingFlags.NonPublic);
            var openS=typeof(EntryPoint).GetMethod("OpenSegments", BindingFlags.Static|BindingFlags.NonPublic);
            bool a=false,b=false;
            for(int i=0;i<code.Count;i++){
                var ci=code[i];
                if(!a && ci.opcode==OpCodes.Ldc_R8 && ci.operand is double d && d==3.0
                   && i+2<code.Count && code[i+1].operand is MethodInfo fm && fm.Name=="FromSeconds"
                   && code[i+2].operand is MethodInfo sm && sm.Name=="set_SegmentDuration"){
                    ci.opcode=OpCodes.Call; ci.operand=segS;
                    code.Insert(i+1, new CodeInstruction(OpCodes.Conv_R8));
                    a=true; L("Trans_FastOpen: duración de segmento"); continue;
                }
                if(!b && ci.opcode==OpCodes.Ldc_I4_2
                   && i>0 && code[i-1].opcode==OpCodes.Ldfld && code[i-1].operand is FieldInfo nf && nf.Name.IndexOf("numSegments",StringComparison.Ordinal)>=0
                   && i+1<code.Count && (code[i+1].opcode==OpCodes.Blt||code[i+1].opcode==OpCodes.Blt_S)){
                    ci.opcode=OpCodes.Call; ci.operand=openS;
                    b=true; L("Trans_FastOpen: nº de segmentos de apertura");
                }
            }
            if(!a) L("Trans_FastOpen: FromSeconds(3) NO hallado");
            return code;
        }

        // ===== live-hls-window =====
        static Array WindowArray(object arrObj, int segLen){
            try{ var a=arrObj as Array; if(a==null) return a;
                int keep=EmbyNoShare.LiveWindowCode.Keep(segLen);
                if(keep<=0 || a.Length<=keep) return a;
                var el=a.GetType().GetElementType(); var res=Array.CreateInstance(el, keep);
                Array.Copy(a, a.Length-keep, res, 0, keep); return res;
            }catch(Exception e){ L("ERR winarr "+e.Message); return arrObj as Array; }
        }
        static object LiveWindow(object listObj, object job, int segLen, object sb, object self){
            try{
                var list=listObj as IList; if(list==null) return listObj;
                string s=Environment.GetEnvironmentVariable("EMBY_LIVE_HLS_WINDOW_MINUTES"); if(string.IsNullOrEmpty(s)) s="30";
                if(!int.TryParse(s, out int min)||min<=0||segLen<=0) return listObj;
                var replace=sb.GetType().GetMethod("Replace", new[]{typeof(string),typeof(string)});
                replace?.Invoke(sb, new object[]{"#EXT-X-PLAYLIST-TYPE:EVENT",""});
                int keep=min*60/segLen; if(keep<10) keep=10;
                int k=list.Count-keep; if(k<=0) return listObj;
                replace?.Invoke(sb, new object[]{"#EXT-X-MEDIA-SEQUENCE:0","#EXT-X-MEDIA-SEQUENCE:"+k});
                var fs=Prop(self,"FileSystem"); var jobPath=Prop(job,"Path") as string; string dir=null;
                if(fs!=null && jobPath!=null){ var gdn=fs.GetType().GetMethod("GetDirectoryName", new[]{typeof(string)}); dir=gdn?.Invoke(fs, new object[]{jobPath}) as string; }
                if(fs!=null && dir!=null){
                    var del=fs.GetType().GetMethods().FirstOrDefault(m=>m.Name=="DeleteFile" && m.GetParameters().Length>=1 && m.GetParameters()[0].ParameterType==typeof(string));
                    for(int i=Math.Max(0,k-20); i<k; i++){
                        try{ var seg=list[i]; var fn=Prop(seg,"Filename") as string; if(fn==null) continue; var full=Path.Combine(dir, fn);
                            var pars=del.GetParameters(); var argv=new object[pars.Length]; argv[0]=full; for(int aa=1;aa<pars.Length;aa++) argv[aa]=false; del.Invoke(fs, argv);
                        }catch{}
                    }
                }
                var rr=list.GetType().GetMethod("RemoveRange", new[]{typeof(int),typeof(int)}); rr?.Invoke(list, new object[]{0,k});
                return listObj;
            }catch(Exception e){ L("ERR hlswindow "+e.Message); return listObj; }
        }
        static CodeInstruction LoadForStore(CodeInstruction st){
            if(st.opcode==OpCodes.Stloc_0) return new CodeInstruction(OpCodes.Ldloc_0);
            if(st.opcode==OpCodes.Stloc_1) return new CodeInstruction(OpCodes.Ldloc_1);
            if(st.opcode==OpCodes.Stloc_2) return new CodeInstruction(OpCodes.Ldloc_2);
            if(st.opcode==OpCodes.Stloc_3) return new CodeInstruction(OpCodes.Ldloc_3);
            if(st.opcode==OpCodes.Stloc_S||st.opcode==OpCodes.Stloc) return new CodeInstruction(OpCodes.Ldloc, st.operand);
            return null;
        }
        static IEnumerable<CodeInstruction> Trans_HlsWindow(IEnumerable<CodeInstruction> ins){
            var code=ins.ToList();
            var seg=FindType("SegmentInfo");
            // ruta nueva: arr = job?.GetLivePlaylistSegments() ?? Array.Empty<SegmentInfo>()
            bool newer=code.Any(c=>(c.opcode==OpCodes.Callvirt||c.opcode==OpCodes.Call) && c.operand is MethodInfo gm && gm.Name=="GetLivePlaylistSegments");
            if(newer){
                int ei=code.FindIndex(c=>(c.opcode==OpCodes.Call) && c.operand is MethodInfo em && em.Name=="Empty" && em.DeclaringType!=null && em.DeclaringType.Name=="Array");
                if(ei<0 || ei+1>=code.Count){ L("HlsWindow(nuevo): sin Array.Empty"); return code; }
                var st=code[ei+1]; var ld=LoadForStore(st); if(ld==null){ L("HlsWindow(nuevo): store no reconocido"); return code; }
                var winArr=typeof(EntryPoint).GetMethod("WindowArray", BindingFlags.Static|BindingFlags.NonPublic);
                var arrType=seg!=null?seg.MakeArrayType():typeof(object[]);
                code.InsertRange(ei+2, new[]{
                    new CodeInstruction(ld.opcode, ld.operand),
                    new CodeInstruction(OpCodes.Ldarg, 4),               // segmentLength (param3 -> arg4, instancia)
                    new CodeInstruction(OpCodes.Call, winArr),
                    new CodeInstruction(OpCodes.Castclass, arrType),
                    new CodeInstruction(st.opcode, st.operand),
                });
                L("Trans_HlsWindow insertado (ruta nueva)");
                return code;
            }
            // ruta antigua: Enumerable.ToList<SegmentInfo>()  ->  LiveWindow(list, job, segLen, sb, this)
            int ti=code.FindIndex(c=>(c.opcode==OpCodes.Call||c.opcode==OpCodes.Callvirt) && c.operand is MethodInfo tm && tm.Name=="ToList" && tm.DeclaringType!=null && tm.DeclaringType.FullName=="System.Linq.Enumerable");
            if(ti<0){ L("HlsWindow(antiguo): sin ToList"); return code; }
            int ni=code.FindIndex(c=>c.opcode==OpCodes.Newobj && c.operand is ConstructorInfo ci && ci.DeclaringType!=null && ci.DeclaringType.Name=="StringBuilder");
            if(ni<0 || ni+1>=code.Count){ L("HlsWindow(antiguo): sin StringBuilder"); return code; }
            var sbLoad=LoadForStore(code[ni+1]); if(sbLoad==null){ L("HlsWindow(antiguo): sb store no reconocido"); return code; }
            var helper=typeof(EntryPoint).GetMethod("LiveWindow", BindingFlags.Static|BindingFlags.NonPublic);
            var listType=seg!=null?typeof(List<>).MakeGenericType(seg):typeof(IList);
            code.InsertRange(ti+1, new[]{
                new CodeInstruction(OpCodes.Ldarg, 2),   // job (TranscodingJob)
                new CodeInstruction(OpCodes.Ldarg, 4),   // segmentLength
                new CodeInstruction(sbLoad.opcode, sbLoad.operand), // sb
                new CodeInstruction(OpCodes.Ldarg_0),    // this
                new CodeInstruction(OpCodes.Call, helper),
                new CodeInstruction(OpCodes.Castclass, listType),
            });
            L("Trans_HlsWindow insertado (ruta antigua)");
            return code;
        }

        // ===== live-subtitles-all =====
        static void Pre_SubsAll(object[] __args){
            try{
                var req=__args[0]; var src=__args[1]; if(src==null||req==null) return;
                if(!(Prop(src,"IsInfiniteStream") is bool b && b)) return;
                if((Prop(req,"SubtitleStreamIndexes") as string)=="-1"){
                    var p=req.GetType().GetProperty("SubtitleStreamIndexes", BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic);
                    p?.SetValue(req, null);
                }
            }catch(Exception e){L("ERR subsall "+e.Message);}
        }

        // ===== live-subtitles-job =====
        static MethodInfo _getJobMI; static FieldInfo _jobsFI; static MethodInfo _registerMI; static bool _subsJobInit;
        static object FindLiveJob(object manager, object req){
            try{
                if(!_subsJobInit){
                    var mt=manager.GetType();
                    _getJobMI=mt.GetMethods(BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic).FirstOrDefault(m=>m.Name=="GetTranscodingJob" && m.GetParameters().Length==1 && m.GetParameters()[0].ParameterType==typeof(string));
                    for(var t=mt; t!=null && _jobsFI==null; t=t.BaseType)
                        foreach(var f in t.GetFields(BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic))
                            if(f.FieldType.Name.StartsWith("List`1")){ _jobsFI=f; break; }
                    _registerMI=mt.GetMethods(BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic).FirstOrDefault(m=>m.Name=="RegisterSegmentedPlaySession" && m.GetParameters().Length==2);
                    _subsJobInit=true;
                }
                for(int n=0;;n++){
                    var psid=Prop(req,"PlaySessionId") as string;
                    var job=_getJobMI?.Invoke(manager, new object[]{psid});
                    if(job!=null) return job;
                    var ls=Prop(req,"LiveStreamId") as string;
                    if(ls!=null){
                        object[] all=null;
                        try{ var lst=_jobsFI?.GetValue(manager) as IEnumerable; if(lst!=null) all=lst.Cast<object>().ToArray(); }catch{}
                        if(all!=null) foreach(var j in all){
                            if((Prop(j,"LiveStreamId") as string)==ls){
                                var st=Prop(j,"OriginalState");
                                if(psid!=null && st!=null && _registerMI!=null){ try{ _registerMI.Invoke(manager, new object[]{psid, st}); }catch{} }
                                return j;
                            }
                        }
                    }
                    if(n>=40) return null;
                    Task.Delay(500).Wait();
                }
            }catch(Exception e){ L("ERR findjob "+e.Message); return null; }
        }
        static string WaitForFile(string path, object fs){
            try{ var fe=fs?.GetType().GetMethod("FileExists", new[]{typeof(string)});
                for(int n=0;n<30;n++){ if(fe!=null && (bool)fe.Invoke(fs, new object[]{path})) break; Task.Delay(500).Wait(); } }catch{}
            return path;
        }
        static IEnumerable<CodeInstruction> Trans_SubsJob(IEnumerable<CodeInstruction> ins){
            var code=ins.ToList();
            var find=typeof(EntryPoint).GetMethod("FindLiveJob", BindingFlags.Static|BindingFlags.NonPublic, null, new[]{typeof(object),typeof(object)}, null);
            var waitFile=typeof(EntryPoint).GetMethod("WaitForFile", BindingFlags.Static|BindingFlags.NonPublic);
            var job=FindType("TranscodingJob");
            int repl=0;
            for(int i=0;i<code.Count;i++){
                if(code[i].opcode==OpCodes.Callvirt && code[i].operand is MethodInfo m && m.Name=="GetTranscodingJob"
                   && i>0 && (code[i-1].opcode==OpCodes.Callvirt||code[i-1].opcode==OpCodes.Call) && code[i-1].operand is MethodInfo pm && pm.Name=="get_PlaySessionId"){
                    code[i-1].opcode=OpCodes.Nop; code[i-1].operand=null;
                    code[i].opcode=OpCodes.Call; code[i].operand=find;
                    if(job!=null){ code.Insert(i+1, new CodeInstruction(OpCodes.Castclass, job)); i++; }
                    repl++;
                }
            }
            int pc=code.FindIndex(c=>(c.opcode==OpCodes.Callvirt||c.opcode==OpCodes.Call) && c.operand is MethodInfo gm && gm.Name=="GetSubtitleVariantPlaylistPath");
            if(pc>=0){
                int fsi=code.FindIndex(c=>(c.opcode==OpCodes.Callvirt||c.opcode==OpCodes.Call) && c.operand is MethodInfo fm && fm.Name=="get_FileSystem");
                if(fsi>0){
                    var ownerLoad=code[fsi-1]; var getFs=(MethodInfo)code[fsi].operand;
                    code.InsertRange(pc+1, new[]{
                        new CodeInstruction(ownerLoad.opcode, ownerLoad.operand),
                        new CodeInstruction(OpCodes.Callvirt, getFs),
                        new CodeInstruction(OpCodes.Call, waitFile),
                    });
                    L("Trans_SubsJob: WaitForFile insertado");
                } else L("Trans_SubsJob: get_FileSystem no hallado");
            }
            L("Trans_SubsJob: "+repl+" GetTranscodingJob sustituidos");
            return code;
        }

        // ===== subtitles-ocr-keep-codec =====
        static IEnumerable<CodeInstruction> Trans_OcrKeepCodec(IEnumerable<CodeInstruction> ins){
            var code=ins.ToList();
            int ci=code.FindIndex(c=>(c.opcode==OpCodes.Callvirt||c.opcode==OpCodes.Call) && c.operand is MethodInfo m && m.Name=="SupportsSubtitleConversionTo" && m.GetParameters().Length==5);
            if(ci<2){ L("OcrKeepCodec: sin SupportsSubtitleConversionTo(5)"); return code; }
            int ctx=ci-2;
            if((code[ctx].opcode==OpCodes.Callvirt||code[ctx].opcode==OpCodes.Call) && code[ctx].operand is MethodInfo g && g.Name=="get_Context"){
                code[ctx].opcode=OpCodes.Pop; code[ctx].operand=null;
                code.Insert(ctx+1, new CodeInstruction(OpCodes.Ldc_I4_1));
                L("Trans_OcrKeepCodec: contexto -> Static");
            } else L("OcrKeepCodec: patrón get_Context no hallado");
            return code;
        }

        // ===== dvb-subtitle-language =====
        static void SetProp(object inst, string name, object val){ try{ for(var t=inst.GetType(); t!=null; t=t.BaseType){ var p=t.GetProperty(name, BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic); if(p!=null && p.CanWrite){ p.SetValue(inst, val); return; } } }catch{} }
        static void DvbLanguage(object ms, string extradata){
            try{
                if(ms==null||extradata==null) return;
                if(!string.IsNullOrEmpty(Prop(ms,"Language") as string)) return;
                var codec=Prop(ms,"Codec") as string;
                if(!string.Equals(codec,"dvbsub",StringComparison.OrdinalIgnoreCase) && !string.Equals(codec,"dvb_subtitle",StringComparison.OrdinalIgnoreCase)) return;
                int p=extradata.IndexOf(": ", StringComparison.Ordinal); if(p<0) return; p+=2;
                if(extradata.Length < p+12) return;
                int page=Convert.ToInt32(extradata.Substring(p,4),16);
                if((page & 0x8000)==0) return;
                int c1=((page>>10)&31)-1, c2=((page>>5)&31)-1, c3=(page&31)-1;
                const string A="abcdefghijklmnopqrstuvwxyz";
                if(c1<0||c1>25||c2<0||c2>25||c3<0||c3>25) return;
                SetProp(ms,"Language", ""+A[c1]+A[c2]+A[c3]);
                int type=Convert.ToInt32(extradata.Substring(p+10,2),16);
                if(type>=0x20 && type<=0x25) SetProp(ms,"IsHearingImpaired", true);
            }catch(Exception e){ L("ERR dvb "+e.Message); }
        }
        static IEnumerable<CodeInstruction> Trans_DvbLang(IEnumerable<CodeInstruction> ins, MethodBase __om){
            var code=ins.ToList();
            var ps=__om.GetParameters(); int off=__om.IsStatic?0:1;
            int pi=Array.FindIndex(ps,p=>p.ParameterType.Name=="ProbeStream"); if(pi<0){ L("DvbLang: sin ProbeStream"); return code; }
            int probeArg=pi+off;
            var getExtra=FindGetter(ps[pi].ParameterType, "extradata") ?? FindGetter(ps[pi].ParameterType, "Extradata");
            if(getExtra==null){ L("DvbLang: sin extradata"); return code; }
            var helper=typeof(EntryPoint).GetMethod("DvbLanguage", BindingFlags.Static|BindingFlags.NonPublic);
            int ci=code.FindIndex(c=>(c.opcode==OpCodes.Call||c.opcode==OpCodes.Callvirt) && c.operand is MethodInfo m && m.Name=="NormalizeStreamTitle");
            if(ci<1){ L("DvbLang: sin NormalizeStreamTitle"); return code; }
            var loadStream=code[ci-1];
            code.InsertRange(ci-1, new[]{
                new CodeInstruction(loadStream.opcode, loadStream.operand),
                new CodeInstruction(OpCodes.Ldarg, probeArg),
                new CodeInstruction(OpCodes.Callvirt, getExtra),
                new CodeInstruction(OpCodes.Call, helper),
            });
            L("Trans_DvbLang insertado");
            return code;
        }

        // ===== live-subtitles-headers =====
        static string FixTargetDuration(string s){ try{ return System.Text.RegularExpressions.Regex.Replace(s, "#EXT-X-TARGETDURATION:[0-9](?![0-9])", "#EXT-X-TARGETDURATION:10"); }catch{ return s; } }
        static IEnumerable<CodeInstruction> Trans_SubsHeaders(IEnumerable<CodeInstruction> ins){
            var code=ins.ToList();
            var fix=typeof(EntryPoint).GetMethod("FixTargetDuration", BindingFlags.Static|BindingFlags.NonPublic);
            for(int i=0;i<code.Count-1;i++){
                if(code[i].opcode==OpCodes.Call && code[i].operand is MethodInfo m && m.Name=="AsSpan" && m.GetParameters().Length==1 && m.GetParameters()[0].ParameterType==typeof(string)
                   && code[i+1].opcode==OpCodes.Ldstr && (code[i+1].operand as string)=="playlist.m3u8"){
                    code.Insert(i, new CodeInstruction(OpCodes.Call, fix));
                    L("Trans_SubsHeaders: FixTargetDuration insertado"); break;
                }
            }
            return code;
        }

        // ===== ocr-clean-input =====
        static bool IsLoadOfStore(CodeInstruction ci, CodeInstruction store){
            if(store.opcode==OpCodes.Stloc_0) return ci.opcode==OpCodes.Ldloc_0;
            if(store.opcode==OpCodes.Stloc_1) return ci.opcode==OpCodes.Ldloc_1;
            if(store.opcode==OpCodes.Stloc_2) return ci.opcode==OpCodes.Ldloc_2;
            if(store.opcode==OpCodes.Stloc_3) return ci.opcode==OpCodes.Ldloc_3;
            if(store.opcode==OpCodes.Stloc||store.opcode==OpCodes.Stloc_S)
                return (ci.opcode==OpCodes.Ldloc||ci.opcode==OpCodes.Ldloc_S) && Equals(ci.operand, store.operand);
            return false;
        }
        static IEnumerable<CodeInstruction> Trans_OcrClean(IEnumerable<CodeInstruction> ins){
            var code=ins.ToList();
            int ni=code.FindIndex(c=>c.opcode==OpCodes.Newobj && c.operand is ConstructorInfo ci && ci.DeclaringType!=null && ci.DeclaringType.Name=="graphicsub2text");
            if(ni<0||ni+1>=code.Count){ L("OcrClean: sin graphicsub2text"); return code; }
            var filterType=((ConstructorInfo)code[ni].operand).DeclaringType;
            var valStore=code[ni+1]; var valLoad=LoadForStore(valStore); if(valLoad==null){ L("OcrClean: val store no reconocido"); return code; }
            int di=code.FindIndex(c=>(c.opcode==OpCodes.Callvirt||c.opcode==OpCodes.Call) && c.operand is MethodInfo m && m.Name=="set_delay_when_no_duration");
            if(di<0){ L("OcrClean: sin set_delay_when_no_duration"); return code; }
            int noneI=-1;
            for(int i=0;i<code.Count-1;i++) if(code[i].opcode==OpCodes.Ldstr && (code[i].operand as string)=="none"
                && (code[i+1].opcode==OpCodes.Callvirt||code[i+1].opcode==OpCodes.Call) && code[i+1].operand is MethodInfo si && si.Name=="set_Item"){ noneI=i; break; }
            if(noneI<0){ L("OcrClean: sin \"none\"/set_Item"); return code; }
            var setPre=filterType.GetProperty("preprocess_images", BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic)?.GetSetMethod(true);
            var nctor=typeof(Nullable<bool>).GetConstructor(new[]{typeof(bool)});
            if(setPre==null||nctor==null){ L("OcrClean: sin preprocess_images"); return code; }
            // recolectar seq hacia atrás desde none-1 hasta el load de val (incluido)
            var seq=new List<CodeInstruction>();
            for(int i=noneI-1;i>=0;i--){ seq.Insert(0, code[i]); if(IsLoadOfStore(code[i], valStore)) break; if(seq.Count>8){ L("OcrClean: patrón seq inesperado"); return code; } }
            var add=new List<CodeInstruction>{
                new CodeInstruction(valLoad.opcode, valLoad.operand),
                new CodeInstruction(OpCodes.Ldc_I4_0),
                new CodeInstruction(OpCodes.Newobj, nctor),
                new CodeInstruction(OpCodes.Callvirt, setPre),
            };
            foreach(var sci in seq) add.Add(new CodeInstruction(sci.opcode, sci.operand));
            add.Add(new CodeInstruction(OpCodes.Ldstr, "none"));
            add.Add(new CodeInstruction(code[noneI+1].opcode, code[noneI+1].operand));
            code.InsertRange(di+1, add);
            L("Trans_OcrClean: preprocess_images=false + recognize=none insertados");
            return code;
        }

        // ===== live-subtitles-list + nowait (reemplazo de stub) =====
        static MethodInfo _mGetResult,_mAsSpan,_mGetMime,_mIgnoreCase,_mGetRf,_mGetReq,_mFromResult,_mGetSubPath,_mCurIdx;
        static ConstructorInfo _cDict;
        static MethodInfo _mGetEm,_mGetFs,_mGetHost;
        static bool HarvestSubsRefs(MethodInfo sm, Type svc){
            try{
                var il=PatchProcessor.GetOriginalInstructions(sm);
                foreach(var c in il){
                    if(c.operand is MethodInfo m){
                        if(_mGetResult==null && m.Name=="GetResult" && m.GetParameters().Length==4) _mGetResult=m;
                        else if(_mAsSpan==null && m.Name=="AsSpan" && m.GetParameters().Length==1 && m.GetParameters()[0].ParameterType==typeof(string)) _mAsSpan=m;
                        else if(_mGetMime==null && m.Name=="GetMimeType" && m.GetParameters().Length==1) _mGetMime=m;
                        else if(_mIgnoreCase==null && m.Name=="get_OrdinalIgnoreCase") _mIgnoreCase=m;
                        else if(_mGetRf==null && m.Name=="get_ResultFactory") _mGetRf=m;
                        else if(_mGetReq==null && m.Name=="get_Request" && m.GetParameters().Length==0) _mGetReq=m;
                        else if(_mFromResult==null && m.Name=="FromResult") _mFromResult=m;
                        else if(_mGetSubPath==null && m.Name=="GetSubtitleVariantPlaylistPath") _mGetSubPath=m;
                        else if(_mCurIdx==null && m.Name=="get_CurrentSubtitleStreamIndex") _mCurIdx=m;
                        else if(_mGetEm==null && m.Name=="get_EncodingManager") _mGetEm=m;
                        else if(_mGetFs==null && m.Name=="get_FileSystem") _mGetFs=m;
                    } else if(c.operand is ConstructorInfo ct && _cDict==null && ct.DeclaringType!=null && ct.DeclaringType.Name.StartsWith("Dictionary`2") && ct.GetParameters().Length==1) _cDict=ct;
                }
                // Task.FromResult<object> no aparece en el state machine async (usa SetResult); resolver directo
                if(_mFromResult==null) _mFromResult=typeof(System.Threading.Tasks.Task).GetMethods(BindingFlags.Static|BindingFlags.Public).FirstOrDefault(m=>m.Name=="FromResult" && m.IsGenericMethodDefinition && m.GetParameters().Length==1);
                return _mGetResult!=null && _mAsSpan!=null && _mGetMime!=null && _mIgnoreCase!=null && _mGetRf!=null && _mGetReq!=null && _mFromResult!=null && _cDict!=null;
            }catch(Exception e){ L("Harvest FALLA "+e.Message); return false; }
        }
        static string BuildSubtitleText(object self, object req){
            try{
                var em=Prop(self,"EncodingManager"); var fs=Prop(self,"FileSystem");
                object job = em!=null? FindLiveJob(em, req, true) : null;   // sin esperas
                if(job==null){
                    try{ var host=Prop(self,"ApplicationHost"); int port=Convert.ToInt32(Prop(host,"HttpPort")??0);
                        var raw=Prop(Prop(self,"Request"),"RawUrl") as string; EmbyNoShare.LiveSubtitlesCode.StartJob(port, raw); }catch(Exception e){L("ERR startjob "+e.Message);}
                    job = em!=null? FindLiveJob(em, req, true) : null;
                }
                string video=null, subs=null;
                int idx=0; try{ idx=Convert.ToInt32(Prop(req,"CurrentSubtitleStreamIndex")??0); }catch{}
                if(job!=null){ video=Prop(job,"Path") as string;
                    if(_mGetSubPath!=null && fs!=null && video!=null){ try{ subs=_mGetSubPath.Invoke(null, new object[]{fs, video, idx}) as string; }catch(Exception e){L("ERR subpath "+e.Message);} } }
                int segLen=0; try{ segLen=Convert.ToInt32(Prop(req,"SubtitleSegmentLength")??0); }catch{}
                bool ready=false;
                if(subs!=null && fs!=null){ var fe=fs.GetType().GetMethod("FileExists", new[]{typeof(string)}); try{ ready = fe!=null && (bool)fe.Invoke(fs, new object[]{subs}); }catch{} }
                var raw2=Prop(Prop(self,"Request"),"RawUrl") as string;
                if(!ready) return FixTargetDuration("#EXTM3U\n#EXT-X-PLAYLIST-TYPE:EVENT\n#EXT-X-VERSION:3\n#EXT-X-MEDIA-SEQUENCE:0\n#EXT-X-ALLOW-CACHE:YES\n#EXT-X-TARGETDURATION:"+segLen+"\n");
                var text=EmbyNoShare.LiveSubtitlesCode.Build(video, subs, raw2, segLen);
                return FixTargetDuration(text);
            }catch(Exception e){ L("ERR buildsubs "+e.Message); return "#EXTM3U\n#EXT-X-PLAYLIST-TYPE:EVENT\n#EXT-X-VERSION:3\n#EXT-X-MEDIA-SEQUENCE:0\n#EXT-X-TARGETDURATION:6\n"; }
        }
        // sobrecarga de FindLiveJob con opción sin esperas
        static object FindLiveJob(object manager, object req, bool noWait){
            if(!noWait) return FindLiveJob(manager, req);
            try{
                if(!_subsJobInit){ var mt=manager.GetType();
                    _getJobMI=mt.GetMethods(BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic).FirstOrDefault(m=>m.Name=="GetTranscodingJob" && m.GetParameters().Length==1 && m.GetParameters()[0].ParameterType==typeof(string));
                    for(var t=mt; t!=null && _jobsFI==null; t=t.BaseType) foreach(var f in t.GetFields(BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic)) if(f.FieldType.Name.StartsWith("List`1")){ _jobsFI=f; break; }
                    _registerMI=mt.GetMethods(BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic).FirstOrDefault(m=>m.Name=="RegisterSegmentedPlaySession" && m.GetParameters().Length==2);
                    _subsJobInit=true; }
                var psid=Prop(req,"PlaySessionId") as string;
                var job=_getJobMI?.Invoke(manager, new object[]{psid});
                if(job!=null) return job;
                var ls=Prop(req,"LiveStreamId") as string;
                if(ls!=null){ object[] all=null; try{ var lst=_jobsFI?.GetValue(manager) as IEnumerable; if(lst!=null) all=lst.Cast<object>().ToArray(); }catch{}
                    if(all!=null) foreach(var j in all) if((Prop(j,"LiveStreamId") as string)==ls){ var st=Prop(j,"OriginalState"); if(psid!=null && st!=null && _registerMI!=null){ try{ _registerMI.Invoke(manager, new object[]{psid, st}); }catch{} } return j; } }
                return null;
            }catch(Exception e){ L("ERR findjobnw "+e.Message); return null; }
        }
        static IEnumerable<CodeInstruction> Trans_SubsStub(IEnumerable<CodeInstruction> ins){
            var build=typeof(EntryPoint).GetMethod("BuildSubtitleText", BindingFlags.Static|BindingFlags.NonPublic);
            var fromObj = _mFromResult.IsGenericMethodDefinition ? _mFromResult.MakeGenericMethod(typeof(object)) : _mFromResult;
            var code=new List<CodeInstruction>{
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Callvirt, _mGetRf),
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Callvirt, _mGetReq),
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Ldarg_1),
                new CodeInstruction(OpCodes.Call, build),
                new CodeInstruction(OpCodes.Call, _mAsSpan),
                new CodeInstruction(OpCodes.Ldstr, "playlist.m3u8"),
                new CodeInstruction(OpCodes.Call, _mGetMime),
                new CodeInstruction(OpCodes.Call, _mIgnoreCase),
                new CodeInstruction(OpCodes.Newobj, _cDict),
                new CodeInstruction(OpCodes.Callvirt, _mGetResult),
                new CodeInstruction(OpCodes.Call, fromObj),
                new CodeInstruction(OpCodes.Ret),
            };
            L("Trans_SubsStub: cuerpo reemplazado");
            return code;
        }

        public void Dispose(){}
    }
}
