const $ = sel => document.querySelector(sel)
const all = sel => [...document.querySelectorAll(sel)]
const labels = all('[data-zh]').map(node => [node, node.textContent])
const ariaLabels = all('[data-aria-zh]').map(node => [node, node.getAttribute('aria-label')])
const requestedLang = new URLSearchParams(location.search).get('lang')
// An explicit link overrides the saved choice for this visit only.
let savedLang
try { savedLang = localStorage.getItem('sm-lang') } catch {}
const browserLang = /^zh(?:-|$)/i.test(navigator.language) ? 'zh' : 'en'
const initialLang = [requestedLang, savedLang, browserLang].find(lang => lang === 'zh' || lang === 'en')
let en = initialLang === 'en'
const tr = (zh, english) => en ? english : zh
const reduceMotion = matchMedia('(prefers-reduced-motion: reduce)')

function ring(pair, mouse=79, keyboard=62) {
  const track = '#303745'
  function circle(r,value) {
    return '<circle cx="50" cy="50" r="'+r+'" stroke="'+track+'" /><circle transform="rotate(-90 50 50)" cx="50" cy="50" r="'+r+'" pathLength="100" stroke="var(--green)" stroke-dasharray="'+value+' 100" class="stroke" />'
  }
  function half(d,value) {
    const color = value<11?'#ef7167':value<25?'var(--amber)':'var(--green)'
    return '<path d="'+d+'" stroke="'+track+'"/><path d="'+d+'" stroke="'+color+'" pathLength="100" stroke-dasharray="'+value+' 100" opacity="'+(value>0?1:0)+'" class="stroke" />'
  }
  const device = half('M7 40 A44 44 0 0 1 93 40',mouse) + half('M7 60 A44 44 0 0 0 93 60',keyboard) +
    '<g stroke="currentColor" stroke-width="2.9"><rect x="41.5" y="21" width="17" height="24" rx="8.5"/><path d="M50 27v5"/><rect x="34" y="56" width="32" height="20" rx="3"/><path d="M40 62h20m-20 4.5h20" stroke-dasharray=".35 4.55"/><path d="M44 71h12"/></g>'
  const quota = circle(44,78) + circle(29.5,62) + '<use href="#bot" x="34" y="34" width="32" height="32" stroke="none"/>'
  return '<svg aria-hidden="true" viewBox="0 0 100 100" fill="none" stroke-linecap="round" stroke-width="10.6">'+(pair?device:quota)+'</svg>'
}
all('.quota').forEach(el=>el.innerHTML=ring(false))
all('.battery').forEach(el=>el.innerHTML=ring(true))
for (const device of ['mouse','keyboard']) {
  $('#'+device).oninput=()=>{
    const slider = $('#'+device)
    const arc = all('.battery.big .stroke')[device==='mouse'?0:1]
    arc.style.animation='none'
    arc.setAttribute('stroke-dasharray',slider.value+' 100')
    arc.style.stroke=slider.value<11?'#ef7167':slider.value<25?'var(--amber)':'var(--green)'
    arc.style.opacity=slider.value>0?1:0
  }
}
const tabs = all('.tabs button')
function selectTab(index) {
  tabs.forEach((tab,i)=>{
    tab.setAttribute('aria-selected',String(index===i))
    tab.tabIndex=index===i?0:-1
    $('#'+tab.getAttribute('aria-controls')).hidden=index!==i
  })
  refreshBark()
}
tabs.forEach((tab,i)=>{
  tab.onclick=()=>selectTab(i)
  tab.onkeydown=event=>{
    const n=({ArrowRight:(i+1)%4,ArrowLeft:(i+3)%4,Home:0,End:3})[event.key]
    if (n===undefined) return
    event.preventDefault()
    selectTab(n)
    tabs[n].focus()
  }
})
$('#island').onclick=()=>{
  selectTab(0)
  $('#features').scrollIntoView()
  tabs[0].focus({preventScroll:true})
}
function buildSessions(){
  const servers = [
    [['api',tr('回归测试','Regression tests'),'running','14m'],['auth',tr('接口重构','API refactor'),'running','8m']],
    [['web',tr('登录流程','Sign-in flow'),'pending','6m'],['web',tr('表单校验','Form validation'),'done','']],
    [['docs',tr('更新文档','Update docs'),'done',''],['docs',tr('整理示例','Edit examples'),'done','']]
  ]
  const state={running:tr('执行中','Running'),pending:tr('待回复','Waiting'),done:tr('已完成','Done')}
  const cards=all('.servers details')
  $('.servers').innerHTML=servers.map((list,index)=>{
    const open = cards[index]?.open ?? true
    const tiles=list.map(([project,name,status,elapsed])=>
      '<div class="task '+status+'"><span><small>'+project+' · </small>'+name+'</span><div><i></i>'+state[status]+'<b>'+elapsed+'</b></div></div>').join('')
    return '<details '+(open?'open':'')+'><summary>0'+(index+1)+'<i></i><small>'+tr('已连接','Connected')+'</small></summary>'+tiles+'</details>'
  }).join('')
}
// Use the visitor's local clock. Keep each simulated alert's original sent time.
const alerts = all('.notes>div').map(node=>({node, sent:null}))
let barkTimer
function localTime(ms) {
  const d=new Date(ms)
  return [d.getHours(),d.getMinutes()].map(v=>String(v).padStart(2,'0')).join(':')
}
function alertAge(minutes) {
  if(minutes<1) return tr('现在','now')
  if(minutes<60) return tr(minutes+' 分钟前',minutes+'m ago')
  if(minutes<1440) return tr(Math.floor(minutes/60)+' 小时前',Math.floor(minutes/60)+'h ago')
  return tr(Math.floor(minutes/1440)+' 天前',Math.floor(minutes/1440)+'d ago')
}
function refreshBark() {
  clearTimeout(barkTimer)
  if($('#bark').hidden || document.hidden) return
  const now=Date.now()
  $('#bark-clock').textContent=localTime(now)
  let next=60000-now%60000
  alerts.forEach((alert,i)=>{
    // Start the examples on first view, even if the page has been open a while.
    alert.sent ??= now-i*180000
    const elapsed=Math.max(0,now-alert.sent)
    const time=alert.node.querySelector('time')
    const age=alert.node.querySelector('small span')
    const label=alertAge(Math.floor(elapsed/60000))
    if(age.textContent!==label) age.textContent=label
    const stamp=localTime(alert.sent)
    if(time.textContent!==stamp) time.textContent=stamp
    next=Math.min(next,60000-elapsed%60000)
  })
  barkTimer=setTimeout(refreshBark,next+20)
}
for(const alert of alerts) {
  $('#'+alert.node.id.replace('note-','')).onclick=()=>{
    alert.sent=Date.now()
    $('.notes').prepend(alert.node)
    refreshBark()
  }
}
document.addEventListener('visibilitychange',refreshBark)
window.addEventListener('pageshow',refreshBark)
window.addEventListener('focus',refreshBark)
function linkedTab() {
  return tabs.findIndex(tab=>'#'+tab.id===location.hash)
}
selectTab(Math.max(0,linkedTab()))
window.addEventListener('hashchange',()=>{
  const tab=linkedTab()
  if(tab>=0) selectTab(tab)
})

function translate(){
  document.documentElement.lang=en?'en':'zh-CN'
  document.title=tr('SessionMonitor · Windows 上的 Codex 会话监控','SessionMonitor · Codex sessions on Windows')
  for (const [node,english] of labels) node.textContent=en?english:node.dataset.zh
  for (const [node,english] of ariaLabels) node.setAttribute('aria-label',en?english:node.dataset.ariaZh)
  $('.lang span').textContent=tr('EN','中文')
  $('.lang span').lang=tr('en','zh-CN')
  $('.lang').ariaLabel=tr('切换为英文','Switch to Chinese')
  $('#guide').href='https://github.com/HaoYang-98/session-monitor/blob/main/docs/'+tr('zh-CN','en-US')+'/getting-started.md'
  buildSessions()
  refreshBark()
  const choices=$('.choices')
  choices.replaceChildren()
  all('#downloads a').forEach((link,i)=>{
    const option=link.cloneNode(true)
    const hint=document.createElement('small')
    hint.textContent=i?tr('解压后运行 SessionMonitor.exe','Extract and run SessionMonitor.exe'):tr('运行安装程序，按提示安装','Run the installer and follow the steps')
    option.querySelector('span').append(hint)
    choices.append(option)
  })
}
translate()
$('.lang').onclick=()=>{
  en=!en
  translate()
  lessonSubtitles.mode=en?'showing':'disabled'
  if(captions) captions.mode=en?'showing':'disabled'
  try{localStorage.setItem('sm-lang',en?'en':'zh')}catch{}
  if(requestedLang){
    const url=new URL(location.href)
    url.searchParams.delete('lang')
    history.replaceState(history.state,'',url)
  }
}
let reset
$('#copy').onclick=async()=>{
  clearTimeout(reset)
  const cmd=$('code')
  try{
    await navigator.clipboard.writeText(cmd.textContent)
    $('#copy').textContent=tr('已复制','Copied')
  }catch{
    const sel=getSelection(),range=document.createRange()
    range.selectNodeContents(cmd)
    sel.removeAllRanges()
    sel.addRange(range)
    $('#copy').textContent=document.execCommand('copy')?tr('已复制','Copied'):tr('已选中','Selected')
  }
  reset=setTimeout(()=>$('#copy').textContent=tr('复制','Copy'),1700)
}

const player=$('#player')
const lesson=$('#lesson')
const playLesson=$('.lesson-play')
lesson.controls=false
playLesson.hidden=false
playLesson.onclick=()=>{
  lesson.play().catch(()=>{ lesson.controls=true;playLesson.hidden=true })
}
const lessonSubtitles=lesson.querySelector('track').track
lessonSubtitles.mode=en?'showing':'disabled'
const chapters=all('.chapters button')
const cues=[
  [0,3.8,'Which Codex session needs your reply?'],
  [4,7.9,'Monitor Codex across Linux servers over SSH.'],
  [8,11.24,'Expand the island for a view of all your servers.'],
  [11.25,13.9,'The sign-in flow on server 02 needs a reply.'],
  [14,16.4,'Check your five-hour and weekly Codex limits.'],
  [16.4,18.94,'The next reset is in 2 hours and 14 minutes.'],
  [19,21.08,'Get Bark alerts on your iPhone, wherever you are.'],
  [21.09,24.46,'Waiting for input · Server 02 · Sign-in flow'],
  [24.47,27.92,'Complete · Server 01 · Regression tests'],
  [28,31.92,'Mouse above, keyboard below. Available when Windows reports battery levels.'],
  [32,37.55,'SessionMonitor for Windows · Installer and portable ZIP on GitHub']
]
const captions=window.VTTCue && player.addTextTrack('subtitles','English','en')
if(captions) {
  for(const [start,end,text] of cues) captions.addCue(new VTTCue(start,end,text))
  captions.mode=en?'showing':'disabled'
}

// The browser's own controls remain available even when autoplay is blocked.
const dataSaver=navigator.connection?.saveData
let onScreen=false
let held=false
let pagePauses=0
let playTimer
let allowAuto=!reduceMotion.matches && !dataSaver
player.muted=true
function tryPlay() {
  player.play().catch(error=>{
    // A fast scroll can abort a pending play request. A policy refusal needs a gesture.
    if(error.name==='NotAllowedError') held=true
  })
}
function syncPlayer() {
  const rect=player.getBoundingClientRect()
  const top=header.getBoundingClientRect().bottom
  const visible=Math.min(innerHeight,rect.bottom)-Math.max(top,rect.top)
  const ratio=visible/Math.max(1,Math.min(rect.height,innerHeight-top))
  const expanded=document.fullscreenElement===player || player.webkitDisplayingFullscreen ||
    document.pictureInPictureElement===player
  const shouldPlay=!document.hidden && !$('#choice').open && (expanded || ratio>=(onScreen ? .22 : .55))

  if(!dataSaver && player.preload==='none' && rect.top<=innerHeight && rect.bottom>0) {
    player.preload=allowAuto?'auto':'metadata'
  }
  if(shouldPlay===onScreen) return
  onScreen=shouldPlay
  clearTimeout(playTimer)
  if(!onScreen) {
    cancelFilmSeek()
    if(!player.paused){
      pagePauses++
      player.pause()
    }
  }else if(allowAuto && !held && player.paused) {
    // Don't start while the visitor is just passing through via an anchor link.
    playTimer=setTimeout(tryPlay,170)
  }
}
player.addEventListener('play',()=>{
  clearTimeout(playTimer)
  stopLesson()
  held=false
  allowAuto=true
})
player.addEventListener('pause',()=>{
  if(pagePauses) pagePauses--
  else if(!document.hidden && !player.ended) held=true
})
for(const event of ['visibilitychange','fullscreenchange']) document.addEventListener(event,syncPlayer)
for(const event of ['webkitbeginfullscreen','webkitendfullscreen','enterpictureinpicture','leavepictureinpicture']) player.addEventListener(event,syncPlayer)
window.addEventListener('pageshow',syncPlayer)
reduceMotion.addEventListener('change',()=>{
  allowAuto=!reduceMotion.matches && !dataSaver
  if(!allowAuto) {
    clearTimeout(playTimer)
    if(!player.paused)player.pause()
  }
})
// Keep the narrated guide user-initiated. Each video owns its chapter list and seek state.
function bindChapters(video, buttons, target, progress=false) {
  const starts=buttons.map(button=>Number(button.dataset.at))
  function highlight(){
    const time=video.currentTime
    buttons.forEach((button,index)=>{
      const start=starts[index]
      const end=starts[index+1] ?? (video.duration || Infinity)
      if(progress) {
        const ratio=Math.min(1,Math.max(0,(time-start)/(end-start)))
        button.style.setProperty('--fill',(ratio*100).toFixed(2)+'%')
      }
      if(time>=start && (time<end || index===buttons.length-1)) button.setAttribute('aria-current','true')
      else button.removeAttribute('aria-current')
    })
  }
  for(const name of ['timeupdate','seeking','loadedmetadata']) video.addEventListener(name,highlight)
  let revision=0,blobSource
  async function seek(seconds,id) {
    if(id!==revision) return
    // Some servers send 200 instead of 206. Fetch a seekable copy only after a chapter click.
    const ranges=video.seekable
    if(seconds && (!ranges.length || ranges.end(ranges.length-1)===0) && /^https?:/.test(video.currentSrc)) {
      const source=video.currentSrc
      try {
        blobSource??=fetch(source).then(response=>{
          if(!response.ok) throw new Error('Video unavailable')
          return response.blob()
        }).then(blob=>URL.createObjectURL(blob))
        const url=await blobSource
        if(id!==revision) return
        video.src=url
        video.currentTime=seconds
        video.play().catch(()=>{})
        return
      } catch { blobSource=null }
    }
    if(id===revision) video.currentTime=seconds
  }
  buttons.forEach((button,i)=>{
    button.onclick=()=>{
      const rect=video.getBoundingClientRect()
      if(rect.top<header.offsetHeight-1 || rect.bottom>innerHeight) target.scrollIntoView({block:'start',behavior:'instant'})
      const id=++revision
      // Start playback in the gesture handler so iOS can enable the guide's audio.
      if(video.readyState<1) video.addEventListener('loadedmetadata',()=>seek(starts[i],id),{once:true})
      else seek(starts[i],id)
      if(video===player) tryPlay()
      else video.play().catch(()=>{})
    }
  })
  return ()=>{revision++}
}
const cancelFilmSeek=bindChapters(player,chapters,$('#film'),true)
const cancelLessonSeek=bindChapters(lesson,all('.lesson-topics button'),$('.lesson-screen'))
lesson.addEventListener('play',()=>{
  lesson.controls=true
  if(document.activeElement===playLesson) lesson.focus({preventScroll:true})
  playLesson.hidden=true
  clearTimeout(playTimer)
  cancelFilmSeek()
  if(!player.paused) player.pause()
})
function stopLesson(){
  cancelLessonSeek()
  if(!lesson.paused) lesson.pause()
}
function checkLesson(){
  if(lesson.paused || document.pictureInPictureElement===lesson || document.fullscreenElement===lesson || lesson.webkitDisplayingFullscreen) return
  const r=lesson.getBoundingClientRect()
  if(document.hidden || $('#choice').open || r.top>=innerHeight || r.bottom<=header.offsetHeight) stopLesson()
}
document.addEventListener('visibilitychange',checkLesson)

$('#get').onclick=()=>{
  stopLesson()
  $('#choice').showModal()
  syncPlayer()
}
$('#choice').onclose=syncPlayer
all('dialog').forEach(el=>{
  el.querySelector('.close').onclick=()=>el.close()
  el.onclick=e=>{
    if (e.target!==el) return
    const r=el.getBoundingClientRect()
    if(e.clientX<r.left||e.clientX>r.right||e.clientY<r.top||e.clientY>r.bottom) el.close()
  }
})

const header=$('header')
function menu(open){
  header.classList.toggle('open',open)
  $('.menu').setAttribute('aria-expanded',String(open))
}
$('.menu').onclick=()=>menu(!header.classList.contains('open'))
all('nav a,.brand').forEach(el=>el.addEventListener('click',()=>menu(false)))
document.addEventListener('click',e=>{if(!header.contains(e.target))menu(false)})
document.addEventListener('keydown',e=>{if(e.key==='Escape'&&header.classList.contains('open')){menu(false);$('.menu').focus()}})

const sections=all('main>section'),links=all('nav a')
const orbit=window.createOrbit?.(reduceMotion, dataSaver)
let frame
function position(){
  const y=window.scrollY
  header.classList.toggle('solid',y>36)
  let index=0
  sections.forEach((s,i)=>{if(s.getBoundingClientRect().top<=innerHeight*.4)index=i})
  if (y+innerHeight>=document.documentElement.scrollHeight-4)index=links.length-1
  links.forEach((link,i)=>{
    link.classList.toggle('current',index===i)
    if(index===i)link.setAttribute('aria-current','location')
    else link.removeAttribute('aria-current')
  })
  orbit?.update(y)
  checkLesson()
  syncPlayer()
  frame=null
}
position()
for(const k of ['scroll','resize'])addEventListener(k,()=>{if(!frame)frame=requestAnimationFrame(position)},{passive:true})

