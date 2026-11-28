"use strict";
const $=id=>document.getElementById(id), all=q=>Array.from(document.querySelectorAll?.(q)||[]), bridge=window.chrome?.webview;
const pages=["dpi","buttons","performance","sensor","power"];
let frame={values:{},fresh:false,enabled:false},selected="",owner=null,busy=false,requestId=0,requestedContext=null,pendingContextTarget=null,currentPage=0;
let draftX=[],draftY=[],buttonCategory="normal";
const waiting=new Map(),settingViews=new Map(),modeButtons=[];
let lastError="",stateSignature="",mappingSignature="",configurationSignature="";
const changes=new Map();let draining=false;
function changed(key,action,values,target=true){
 changes.set(key,{action,values,target,device:selected});void drain();
}
async function drain(){
 if(draining||busy)return;draining=true;
 try{while(changes.size){const [key,item]=changes.entries().next().value;changes.delete(key);if(item.target&&item.device!==selected)continue;await run(item.action,item.values,item.target);}}
 finally{draining=false;}
}
const specs=[
 {key:"wirelessStrategy",name:"射频策略",options:[[0,"智能调节"],[1,"满格射频"]]},
 {key:"commProtocol",name:"通信协议",options:[[0,"高效协议 Turbo"],[2,"初始协议"]]},

 {key:"motionSync",name:"移动同步",type:"boolean"},{key:"linearCorrection",name:"直线修正",type:"boolean"},{key:"waveCorrection",name:"波浪修正",type:"boolean"},{key:"glassMode",name:"玻璃追踪技术",type:"boolean"},
 {key:"opticalHeight",name:"光学引擎静默高度（mm）",min:.7,max:1.7,step:.1},
 {key:"sensorAngle",name:"传感器角度（°）",min:-30,max:30,step:1},
 {key:"debounceDown",name:"按下去抖延迟（ms）",min:0,max:32,step:1},{key:"debounceUp",name:"抬起去抖延迟（ms）",min:0,max:32,step:1},
 {key:"sleepMinutes",name:"休眠时间（分钟）",min:2,max:120,step:1}
];
function make(tag,props={}){return Object.assign(document.createElement(tag),props)}
function command(command,values={}){
 if(!bridge)return Promise.reject(new Error("此页面需要在 Hhub 中打开。"));
 const id=String(++requestId);return new Promise((resolve,reject)=>{const timer=setTimeout(()=>{waiting.delete(id);reject(new Error("命令尚未确认，请刷新实际状态。"))},18000);waiting.set(id,{resolve,reject,timer});bridge.postMessage({type:"command",id,command,values})});
}
async function run(action,values={},target=true){
 if(busy)return;busy=true;lastError="";render();$("message").textContent="正在与设备通信…";$("message").classList.remove("error");let error;
 try{await command(action,target?{...values,deviceInstanceId:selected}:values);owner=null}
 catch(failure){error=failure.message;lastError=error;render();if(target&&action!=="refresh"){try{await command("refresh",{deviceInstanceId:selected})}catch{}}}
 finally{busy=false;lastError=error||"";owner=null;render();if(error){$("message").textContent=error;$("message").title=error;$("message").classList.add("error")}if(changes.size)queueMicrotask(drain)}
}
function showPage(index){currentPage=Math.max(0,Math.min(pages.length-1,index));pages.forEach((name,i)=>$("page-"+name).classList.toggle("active",i===currentPage));all("[data-tab]").forEach(b=>b.classList.toggle("selected",b.dataset.tab===pages[currentPage]));bridge?.postMessage({type:"section",section:pages[currentPage]})}
function initSettings(){
 for(const spec of specs){
  const holder=$("setting-"+spec.key),row=make("div",{className:"setting-row"}),label=make("label",{textContent:spec.name}),input=make(spec.options?"select":"input",{className:"value-control"}),support=make("div",{className:"support"});
  if(spec.options)input.replaceChildren(...spec.options.map(([v,t])=>new Option(t,String(v))));
  else{input.type=spec.type==="boolean"?"checkbox":"number";if(spec.type!=="boolean")Object.assign(input,{min:spec.min,max:spec.max,step:spec.step,placeholder:"—"})}
  input.id="value-"+spec.key;label.htmlFor=input.id;
  row.append(label,input);let slider;
  const commit=()=>changed(spec.key,"setSetting",{key:spec.key,value:spec.type==="boolean"?input.checked:Number(input.value)});
  input.addEventListener("change",commit);
  holder.className="setting";holder.append(row);
  if(spec.min!==undefined){slider=make("input",{type:"range",min:spec.min,max:spec.max,step:spec.step});slider.addEventListener("input",()=>{input.value=slider.value});slider.addEventListener("change",commit);input.addEventListener("input",()=>{slider.value=input.value});holder.append(slider)}
  holder.append(support);settingViews.set(spec.key,{spec,input,slider,support});
 }
 const modes=[[5,"狂暴竞技模式"],[4,"竞技超核模式"],[3,"超核模式"],[2,"火力模式"],[1,"均衡模式"],[0,"办公模式"]];
 for(const [value,name] of modes){const b=make("button",{className:"mode",type:"button",textContent:name});b.addEventListener("click",()=>changed("performanceMode","setSetting",{key:"performanceMode",value}));$("performance-modes").append(b);modeButtons.push({value,button:b})}
}
function loadStage(state){const i=Number($("stage").value)-1,x=draftX.length?draftX:state?.dpiX,y=draftY.length?draftY:state?.dpiY;if(!x||i<0||i>=x.length)return;$("dpi-x").value=x[i];$("dpi-y").value=y[i];$("linked").checked=x[i]===y[i];$("dpi-y").disabled=busy||$("linked").checked;$("dpi-slider").value=x[i]}
function storeStage(){const i=Number($("stage").value)-1,x=Number($("dpi-x").value),y=$("linked").checked?x:Number($("dpi-y").value);if(i>=0&&i<draftX.length&&Number.isInteger(x)&&Number.isInteger(y)){draftX[i]=x;draftY[i]=y}}
function stageOptions(active){$("stage").replaceChildren(...draftX.map((_,i)=>new Option(String(i+1),String(i+1))));$("stage").value=String(Math.max(1,Math.min(draftX.length,active)));loadStage(frame.values.state)}
function selectedBattery(){const status=frame.values?.batteryStatus;return frame.enabled&&frame.fresh&&status?.deviceId===selected&&Number.isFinite(status.battery)&&status.battery>=0&&status.battery<=100?status:null}
const rates=[125,250,500,1000,2000,4000,8000];
const scans=[1000,2000,4000,8000];
const allowedModes=[[0,1],[0,1],[0,1,2],[1,2,3,4,5],[2,3,4,5],[3,4,5],[3,4,5]];
function estimate(live,state){
 const { performanceMode,wirelessStrategy,keyScanningRate,commProtocol }=state?.advanced||{};
 const table=commProtocol===0?0:commProtocol===2?1:-1;
 const hours=live&&table>=0?window.rapooRuntimeHours[table][[rates.indexOf(state.pollingRate),performanceMode,wirelessStrategy,scans.indexOf(keyScanningRate)+3].join("/")]:null;
 $("battery-estimate").textContent=hours?hours+" 小时":"—";
 $("battery-estimate-status").textContent=hours?"满电连续使用参考":"当前组合暂无续航参考";
}
function rateOptions(id, options, commit){
 return options.map(value=>{
  const button=make("button",{type:"button",textContent:value+" Hz"});
  button.addEventListener("click",()=>commit(value));
  $(id).append(button);
  return {value,button};
 });
}
function renderRateOptions(options,current,live){
 for(const {value,button} of options){
  button.disabled=busy||!live||!Number.isFinite(current);
  button.setAttribute("aria-pressed",String(value===current));
 }
}
const pollingOptions=rateOptions("polling-options",rates,hz=>changed("pollingRate","setPollingRate",{hz}));
const scanOptions=rateOptions("key-scan-options",scans,value=>changed("keyScanningRate","setSetting",{key:"keyScanningRate",value}));
function render(){
 const v=frame.values||{},groups=v.groups||[],state=v.state,advanced=state?.advanced||{};
 if(pendingContextTarget&&state?.instanceIds?.some(id=>id.toLowerCase()===pendingContextTarget.toLowerCase())){selected=state.id;pendingContextTarget=null}
 document.documentElement.dataset.theme=frame.theme||"light";
 if(!groups.some(g=>g.value===selected))selected=groups.some(g=>g.value===v.selectedDevice)?v.selectedDevice:groups.length===1?groups[0].value:"";
 const choice=groups.find(g=>g.value===selected),live=!!(frame.enabled&&frame.fresh&&state&&state.id===selected);
 $("connection-state").textContent=live?(state.connection==="有线"?"USB 有线":"2.4 GHz 无线"):groups.length?"连接待确认":"未连接";
 const battery=selectedBattery();
 $("battery").textContent=battery?`${battery.battery}%`:"";
 $("battery-item").hidden=!battery;
 $("charging").textContent=battery&&battery.charging?"充电中":"";
 const configurations=live&&v.selectedDevice===selected?v.configurations||[]:[];
 const activeConfiguration=configurations.includes(v.activeConfiguration)?v.activeConfiguration:"";
 const nextConfiguration=JSON.stringify([selected,live,configurations,activeConfiguration]);
 const picker=$("configuration");
 if(configurationSignature!==nextConfiguration){
  configurationSignature=nextConfiguration;
  const current=new Option(live?"板载配置":"配置暂不可用","");
  current.disabled=true;
  picker.replaceChildren(current,...configurations.map(name=>new Option(name,name)));

  picker.value=activeConfiguration;
 }
 picker.disabled=busy||!live||!configurations.length;
 picker.title=activeConfiguration||(live?"当前鼠标板载配置":"连接设备并刷新后可读取配置");
 const message=lastError||v.status||"选择连接后刷新";$("message").textContent=message.length>150?message.slice(0,150)+"…":message;$("message").title=message;$("message").classList.toggle("error",!!lastError||!!v.hasError);
 $("dpi-summary").textContent=live?`当前档位 ${state.stage} · ${state.dpiX[state.stage-1]} / ${state.dpiY[state.stage-1]} DPI`:"DPI 尚未读取";
 for(const id of ["dpi-x","dpi-slider","linked"])$(id).disabled=busy||!live;
 $("dpi-y").disabled=busy||!live||$("linked").checked;
 $("add-stage").disabled=busy||!live||state.dpiX.length>=6;
 $("remove-stage").disabled=busy||!live||state.dpiX.length<=1;
 $("rename").disabled=$("display-name").disabled=busy||!selected||!frame.enabled;
 if(document.activeElement!==$("display-name"))$("display-name").value=choice?.name||"";
 const signatureState=JSON.stringify([selected,state?.activeSlot,state?.stage,state?.dpiX,state?.dpiY,state?.pollingRate]);
 if(live&&!busy&&(owner!==selected||stateSignature!==signatureState)){owner=selected;stateSignature=signatureState;draftX=state.dpiX.slice();draftY=state.dpiY.slice();stageOptions(state.stage)}
 const stageSignature=JSON.stringify([live,busy,signatureState]);
 if($("stages").dataset.signature!==stageSignature){
  $("stages").dataset.signature=stageSignature;
  $("stages").replaceChildren(...(live?state.dpiX.map((x,i)=>{
   const current=i+1===state.stage,y=state.dpiY[i];
   const button=make("button",{className:"stage-chip"+(current?" active":""),type:"button",disabled:busy,textContent:(i+1)+" · "+(x===y?x:x+"/"+y)});
   button.setAttribute("aria-pressed",String(current));
   button.addEventListener("click",()=>changed("stage","setStage",{stage:i+1}));
   return button;
  }):[]));
 }
 renderRateOptions(pollingOptions,state?.pollingRate,live);
 renderRateOptions(scanOptions,advanced.keyScanningRate,live);
 estimate(live,state);
 for(const [key,view]of settingViews){const available=live&&advanced[key]!==undefined;view.input.disabled=busy||!available;if(view.apply)view.apply.disabled=busy||!available;if(view.slider)view.slider.disabled=busy||!available;
  const read=JSON.stringify(advanced[key]);
  if(available&&!busy&&(lastError||view.lastRead!==read||document.activeElement!==view.input&&document.activeElement!==view.slider)){if(view.spec.type==="boolean")view.input.checked=!!advanced[key];else view.input.value=String(advanced[key]);if(view.slider)view.slider.value=String(advanced[key]);view.lastRead=read}
  view.support.textContent=available?"":state?.advancedErrors?.[key]||"等待有效设备读数";view.input.title=view.support.textContent;
 }
 $("sleep-enabled").checked=live&&Number(advanced.sleepMinutes)>0;
 const modesForRate=allowedModes[rates.indexOf(state?.pollingRate)]||[];
 for(const {value,button} of modeButtons){
  button.disabled=busy||!live||advanced.performanceMode===undefined||!modesForRate.includes(value);
  button.classList.toggle("active",advanced.performanceMode===value);
  button.setAttribute("aria-pressed",String(advanced.performanceMode===value));
  button.title=modesForRate.includes(value)?"":"当前回报率不支持此模式";
 }
 $("performance-support").textContent=advanced.performanceMode===undefined?"性能模式尚未获得有效读数":"";
 renderButton(live,state);
 const color=v.color||"white",artwork=v.artwork||"assets/vt3s-max-white.svg";all("[data-body-image],#color-preview").forEach(image=>{if(image.getAttribute("src")!==artwork)image.src=artwork});all("[data-color]").forEach(b=>{const chosen=b.dataset.color===color;b.classList.toggle("selected",chosen);b.setAttribute("aria-pressed",String(chosen));b.disabled=busy||!selected||!frame.enabled});
 if(frame.deviceInstanceId&&requestedContext!==frame.deviceInstanceId&&!busy){requestedContext=frame.deviceInstanceId;if(!state?.instanceIds?.some(id=>id.toLowerCase()===requestedContext.toLowerCase())){const target=requestedContext;pendingContextTarget=target;queueMicrotask(()=>run("refresh",{deviceInstanceId:target},false))}}
}
$("configuration").addEventListener("change",()=>{
 const picker=$("configuration"),name=picker.value;
 picker.value=frame.values.activeConfiguration||"";
 if(name&&name!==picker.value)void run("applyConfiguration",{name});
});
const normalActions=[["1","左键"],["4","中键"],["2","右键"],["unsupported:wheelUp","滚轮前滚（写入待确认）"],["unsupported:wheelDown","滚轮后滚（写入待确认）"],["unsupported:wheelLeft","滚轮左滚（写入待确认）"],["unsupported:wheelRight","滚轮右滚（写入待确认）"],["16","前进键"],["8","后退键"],["unsupported:dpiPlus","DPI+（写入待确认）"],["unsupported:dpiMinus","DPI−（写入待确认）"],["unsupported:fire","火力键（写入待确认）"],["unsupported:sniper","狙击键（写入待确认）"],["dpi3","DPI 循环+"],["dpi4","DPI 循环−"],["unsupported:profile","配置切换（写入待确认）"],["unsupported:receiver","接收器切换（写入待确认）"],["7","禁用按键"]];
const consumerActions=[[182,"上一曲"],[181,"下一曲"],[205,"播放/暂停"],[183,"停止"],[233,"音量加"],[234,"音量减"],[226,"静音"]];
function setupActions(){const actions=buttonCategory==="consumer"?consumerActions:normalActions;$("button-action").replaceChildren(...actions.map(([value,label])=>{const option=new Option(label,String(value));option.disabled=String(value).startsWith("unsupported:");return option}));$("normal-action-row").hidden=true;$("action-choices").hidden=buttonCategory!=="normal"&&buttonCategory!=="consumer";$("key-fields").hidden=buttonCategory!=="keyboard"&&buttonCategory!=="combination";$("modifier-fields").hidden=buttonCategory!=="combination";
 $("action-choices").replaceChildren(...actions.map(([value,label])=>{const b=make("button",{type:"button",textContent:label.replace("（写入待确认）","")});b.dataset.action=String(value);b.title=String(value).startsWith("unsupported:")?"该动作写入协议未确认，暂不可设置":label;b.addEventListener("click",()=>{$("button-action").value=String(value);commitButton()});return b}));
 all("[data-category]").forEach(b=>b.classList.toggle("selected",b.dataset.category===buttonCategory))}
function actionLabel(hex){if(!hex)return"未获得有效读数";const b=hex.match(/../g)?.map(x=>parseInt(x,16));if(!b||b.length!==4)return"映射格式未识别";if(b[0]===3)return normalActions.find(([v])=>Number(v)===b[2])?.[1]||"鼠标动作";if(b[0]===8)return b[2]===3?"DPI 循环+":b[2]===4?"DPI 循环−":"DPI 动作";if(b[0]===4)return consumerActions.find(([v])=>v===(b[2]*256+b[3]))?.[1]||"多媒体动作";if(b[0]===2)return"组合键";if(b[0]===0)return"键盘字符";return"厂商动作 · "+hex}
function renderButton(live,state){const button=$("physical-button").value||"left",raw=state?.buttons?.[button],supported=!!(live&&raw);$("button-current").textContent="当前映射："+actionLabel(raw);$("button-support").textContent=supported?"更改即写入，设备回读后同步显示。":state?.advancedErrors?.["button."+button]||"该物理端点尚未确认或未读取到，不能写入。";$("apply-button").disabled=busy||!supported;
 for(const id of ["button-action","key-code","key-capture","mod-ctrl","mod-shift","mod-alt","mod-win"])$(id).disabled=busy||!supported;
 const signature=selected+button+raw;if(supported&&!busy&&signature!==mappingSignature){mappingSignature=signature;const b=raw.match(/../g).map(x=>parseInt(x,16));buttonCategory=({0:"keyboard",2:"combination",3:"normal",4:"consumer",8:"normal"})[b[0]]||"normal";setupActions();if(b[0]===0)$("key-code").value=String(b[2]);else if(b[0]===2){$("key-code").value=String(b[1]);["ctrl","shift","alt","win"].forEach((k,i)=>$("mod-"+k).checked=!!(b[2]&(1<<i)))}else $("button-action").value=b[0]===8?"dpi"+b[2]:String(b[0]===4?b[2]*256+b[3]:b[2]);}
 const physicalNames={left:"左键",right:"右键",middle:"中键",forward:"前进键",back:"后退键",diy:"DIY 键",wheelUp:"滚轮前滚",wheelDown:"滚轮后滚"};$("selected-physical").textContent=physicalNames[button];all("[data-physical]").forEach(b=>{b.classList.toggle("selected",b.dataset.physical===button);b.setAttribute?.("aria-pressed",String(b.dataset.physical===button))});
 const bytes=raw?.match(/../g)?.map(x=>parseInt(x,16));const category=bytes?({0:"keyboard",2:"combination",3:"normal",4:"consumer",8:"normal"})[bytes[0]]:"";const action=bytes?bytes[0]===8?"dpi"+bytes[2]:String(bytes[0]===4?bytes[2]*256+bytes[3]:bytes[2]):"";
 all("[data-action]").forEach(b=>{b.disabled=busy||!supported||b.dataset.action.startsWith("unsupported:");b.classList.toggle("selected",category===buttonCategory&&b.dataset.action===action)});
 all("[data-key-code]").forEach(b=>{b.disabled=busy||!supported;b.classList.toggle("selected",category===buttonCategory&&Number(b.dataset.keyCode)===(bytes?.[0]===2?bytes[1]:bytes?.[2]))});
}
const keys=[];for(let i=0;i<26;i++)keys.push([4+i,String.fromCharCode(65+i)]);for(let i=0;i<10;i++)keys.push([30+i,String((i+1)%10)]);keys.push([40,"Enter"],[41,"Esc"],[42,"Backspace"],[43,"Tab"],[44,"Space"],[76,"Delete"],[79,"Right"],[80,"Left"],[81,"Down"],[82,"Up"]);for(let i=0;i<12;i++)keys.push([58+i,"F"+(i+1)]);
function keyFrom(event){if(/^Key[A-Z]$/.test(event.code))return event.code.charCodeAt(3)-65+4;if(/^Digit[0-9]$/.test(event.code))return event.code.endsWith("0")?39:29+Number(event.code.slice(-1));return keys.find(([,name])=>name===event.key)?.[0]||0}
initSettings();setupActions();$("key-code").replaceChildren(...keys.map(([code,name])=>new Option(name,String(code))));
for(const dpi of [400,800,1200,1600,2400,3200,6400]){const b=make("button",{textContent:String(dpi),type:"button"});b.addEventListener("click",()=>{$("dpi-x").value=dpi;if($("linked").checked)$("dpi-y").value=dpi;$("dpi-slider").value=dpi;storeStage()});$("dpi-presets").append(b)}
all("[data-tab]").forEach(b=>b.addEventListener("click",()=>showPage(pages.indexOf(b.dataset.tab))));
all("[data-category]").forEach(b=>b.addEventListener("click",()=>{buttonCategory=b.dataset.category;if(buttonCategory==="combination"){$("key-code").value="";["ctrl","shift","alt","win"].forEach(k=>$("mod-"+k).checked=false)}setupActions();render()}));
all("[data-color]").forEach(b=>b.addEventListener("click",()=>run("setColor",{color:b.dataset.color})));
$("stage").addEventListener("change",()=>loadStage(frame.values.state));$("linked").addEventListener("change",()=>{$("dpi-y").disabled=$("linked").checked;storeStage()});$("dpi-x").addEventListener("input",storeStage);$("dpi-y").addEventListener("input",storeStage);$("dpi-slider").addEventListener("input",()=>{$("dpi-x").value=$("dpi-slider").value;if($("linked").checked)$("dpi-y").value=$("dpi-slider").value;storeStage()});
$("dpi-form").addEventListener("submit",event=>{event.preventDefault();commitDpi()});
$("add-stage").addEventListener("click",()=>{
 if(draftX.length>=6)return;
 const index=Number($("stage").value)-1;
 changed("table","setDpiTable",{tableX:[...draftX,draftX[index]],tableY:[...draftY,draftY[index]],stage:draftX.length+1});
});
$("remove-stage").addEventListener("click",()=>{
 if(draftX.length<=1)return;
 const index=Number($("stage").value)-1;
 changed("table","setDpiTable",{tableX:draftX.filter((_,i)=>i!==index),tableY:draftY.filter((_,i)=>i!==index),stage:Math.min(index+1,draftX.length-1)});
});
$("rename-form").addEventListener("submit",event=>{event.preventDefault();changed("name","renameDevice",{name:$("display-name").value.trim()})});
$("physical-button").addEventListener("change",render);$("button-form").addEventListener("submit",e=>{e.preventDefault();let actionType=buttonCategory==="normal"?"mouse":buttonCategory,code=Number($("button-action").value),modifiers=0;if(buttonCategory==="normal"&&$("button-action").value.startsWith("dpi")){actionType="dpi";code=Number($("button-action").value.slice(3))}if(buttonCategory==="keyboard"||buttonCategory==="combination")code=Number($("key-code").value);if(buttonCategory==="combination")modifiers=($("mod-ctrl").checked?1:0)|($("mod-shift").checked?2:0)|($("mod-alt").checked?4:0)|($("mod-win").checked?8:0);run("setButton",{button:$("physical-button").value||"left",actionType,code,modifiers})});
$("key-capture").addEventListener("keydown",e=>{e.preventDefault();const code=keyFrom(e);if(!code)return;$("key-code").value=String(code);$("key-capture").value=e.key;$("mod-ctrl").checked=e.ctrlKey;$("mod-shift").checked=e.shiftKey;$("mod-alt").checked=e.altKey;$("mod-win").checked=e.metaKey});
showPage(0);
// Hardware settings commit on change; sliders commit on release, never on every pixel.
function commitDpi(){if(!$("dpi-form").checkValidity())return;storeStage();changed("dpi","setDpi",{dpi:Number($("dpi-x").value),dpiY:$("linked").checked?0:Number($("dpi-y").value),stage:Number($("stage").value)})}
for(const id of ["dpi-x","dpi-y","dpi-slider","linked"])$(id).addEventListener("change",commitDpi);
$("stage").addEventListener("change",()=>changed("stage","setStage",{stage:Number($("stage").value)}));
$("display-name").addEventListener("change",()=>changed("name","renameDevice",{name:$("display-name").value.trim()}));
for(const button of $("dpi-presets").children)button.addEventListener("click",commitDpi);
function commitButton(){const actionType=buttonCategory==="normal"?($("button-action").value.startsWith("dpi")?"dpi":"mouse"):buttonCategory;let code=Number($("button-action").value);if(actionType==="dpi")code=Number($("button-action").value.slice(3));if(actionType==="keyboard"||actionType==="combination")code=Number($("key-code").value);const modifiers=($("mod-ctrl").checked?1:0)|($("mod-shift").checked?2:0)|($("mod-alt").checked?4:0)|($("mod-win").checked?8:0);if(actionType==="combination"&&(!modifiers||code<4)){$("button-support").textContent="选择修饰键和键盘按键后自动生效。";return;}changed("button","setButton",{button:$("physical-button").value||"left",actionType,code,modifiers})}
for(const id of ["button-action","key-code","mod-ctrl","mod-shift","mod-alt","mod-win"])$(id).addEventListener("change",commitButton);
$("key-capture").addEventListener("keyup",commitButton);
all("[data-physical]").forEach(b=>b.addEventListener("click",()=>{$("physical-button").value=b.dataset.physical;mappingSignature="";render()}));
$("keyboard-choices").replaceChildren(...keys.map(([code,name])=>{const b=make("button",{type:"button",textContent:name});b.dataset.keyCode=String(code);b.addEventListener("click",()=>{$("key-code").value=String(code);commitButton()});return b}));
for(const id of ["apply-button","rename"])$(id).hidden=true;
if(bridge){bridge.addEventListener("message",event=>{const message=event.data;if(message.type==="snapshot"){frame=message;render()}else if(message.type==="result"&&waiting.has(message.id)){const pending=waiting.get(message.id);waiting.delete(message.id);clearTimeout(pending.timer);message.success?pending.resolve():pending.reject(new Error(message.error||"操作失败"))}});bridge.postMessage({type:"ready"})}else{render();$("message").textContent="此页由 Hhub 设备卡进入；独立预览不产生硬件数据。"}
