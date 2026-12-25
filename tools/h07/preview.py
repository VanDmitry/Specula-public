"""One local file generated from the 19 December replay. Never copy identifiers."""
from datetime import datetime
import json
from pathlib import Path

rounds={}
for row in map(json.loads,Path("facts.out").read_text(encoding="utf-8").splitlines()):
    data=rounds.setdefault(row["round"],{})
    r={k:row[k] for k in ("result","handshake","tcp","https","tx","rx","events")}
    for k in ("at","completed","valid_until","display_at"):
        r[k]=row[k][11:19] if row[k] else ""
    r["t"]=datetime.fromisoformat(row["at"]).timestamp()
    if row["transport_stage_at"]:
        r["t"]=row["transport_stage_at"]/1e6
    data[row["source"]]=r
assert len(rounds)==183 and all(len(r)==4 for r in rounds.values())
payload=json.dumps(list(rounds.values()),ensure_ascii=True,allow_nan=False).replace("<",r"\u003c")
page="""<!doctype html><html lang="ru"><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>SPECULA · H07 — новые подключения</title>
<style>
*{box-sizing:border-box}body{margin:0;background:#0b141b;color:#edf6f3;font:16px/1.45 system-ui,Segoe UI,sans-serif;font-variant-numeric:tabular-nums}main{max-width:1180px;margin:auto;padding:28px 4vw}header,.row,nav{display:flex;align-items:center;justify-content:space-between;gap:10px;flex-wrap:wrap}
b{color:#8cede3;letter-spacing:2px;font-size:13px}small,footer{font-size:14px;color:#acc3ca}h1{font-size:clamp(23px,3vw,34px);line-height:1.15;font-weight:600;letter-spacing:-.7px;margin:18px 0 10px}p{margin:5px 0 12px;color:#b5cbd1}button{border:1px solid #3a5261;color:#d2e7ee;background:#13222d;padding:8px 13px;border-radius:6px;cursor:pointer;font:inherit;font-size:14px}button:hover,button[aria-pressed=true]{color:#102730;background:#83e5d6}nav{justify-content:flex-start;gap:6px;margin:21px 0 14px}
section,article{background:#111f2a;border:1px solid #29404e;border-radius:12px;padding:17px 19px}#cards{display:grid;grid-template-columns:repeat(3,1fr);gap:10px;margin-bottom:12px}article{border-top:3px solid var(--tone);min-width:0}article b{color:var(--tone)}h2{font-size:20px;line-height:1.25;margin:9px 0}article p{font-size:15px;min-height:44px}article small{display:block;border-top:1px solid #30424d;padding-top:10px}#clock{font-family:Consolas,monospace;font-size:18px;color:#99ebd9}input{flex:1;accent-color:#80e2d4;min-width:100px}#scrub{margin:0 0 13px}svg{display:block;width:100%;min-width:690px}#plot{overflow-x:auto}#note{margin:12px 0 0;color:#cbdbde;font-size:15px}footer{margin-top:16px}#evidence{padding:9px 14px;margin:14px 0;border-left:3px solid #60b7bb;background:#132630}
@media(max-width:770px){#cards{grid-template-columns:1fr}article p{min-height:0}main{padding:16px}section,article{padding:13px}nav button{flex-grow:1}}
</style>
<main><header><b>SPECULA　/　H07</b><small>Стенд　·　NodeA　·　01.01.2030　·　МСК</small></header>
<h1>Рабочий туннель и новые подключения</h1>
<p>183 раунда　·　Рабочий HTTPS подтверждён 183 раза　·　AWG и Xray по 90 успехов, 92 ожидания и одному неясному исходу</p>
<nav id="presets" aria-label="События"></nav>
<div class="row" id="scrub"><span id="clock"></span><input type="range" min="0" max="182" aria-label="Раунд за 19 декабря" id="seek"><span id="index"></span></div>
<div id="cards" aria-live="polite"></div><div id="evidence"></div>
<section><div class="row"><strong>Стадии соединения · мс</strong><small>19 декабря　/　логарифмическая шкала　/　МСК</small></div>
<div id="plot"></div><small>Выберите момент на графике. По горизонтали — начало стадии, для Working и Direct — начало пробы. Пустое кольцо отмечает установленный TCP без подтверждения HTTPS. Пунктир связывает измерения через ожидания.</small></section>
<p id="note">Xray проверен на другой службе. Совпадение рабочего и диагностического профилей не доказано. Длительный обмен не проверялся.</p>
<footer>Локальный повтор H07.2.0. Срок актуальности относится к выбранному раунду. Задержка успешного ответа сама по себе не предсказывает отказ. График всегда показывает срез 19 декабря.</footer></main>
<script>
const data=DATA, el=id=>document.getElementById(id),keys=['working','awg-new','xray-new','direct'],
names=['РАБОЧИЙ ТУННЕЛЬ','НОВЫЙ AWG','НОВЫЙ XRAY','ПРЯМОЙ HTTPS'],colors=['#bcf15b','#ffca54','#fb81d1','#51dce3'],
fmt=v=>v==null?'нет метки':v.toLocaleString('ru-RU',{maximumFractionDigits:1})+' мс',
presets=[['06:40','Xray'],['07:35','AWG'],['07:53','AWG'],['07:56','План'],['09:37','Тайм-аут'],['08.12','Реконструкция'],['18.12','TLS'],['Тест','Недопуск']];
const extras=[
[['Обмен подтверждён','Отдельный HTTPS успешен дважды. Штатный echo не прошёл TCP.','Счётчики рабочего peer росли'],['Нет рукопожатия','Две отправки в разных пробах. Входящих данных нет.','09:14 и 09:20 · причина неизвестна'],['Нет внешнего TCP','Внешнее соединение не установлено.','Внутренний обмен не проверен'],'Туннель работает. Новый AWG не подключился. Ручная реконструкция 8 декабря по отдельным источникам.'],
[['Работает','HTTPS 1 498 мс','14:49:37 · начало'],['Ошибка TLS','Рукопожатие AWG подтверждено за 125,8 мс.','14:49:38 · начало'],['Исход неясен','Попытка TCP. Установление не подтверждено.','14:49:39 · начало'],'18 декабря. Известна проблемная стадия TLS. Причина отказа не установлена.'],
[['Работает','Малый ответ получен.','Тестовые данные'],['Нет допуска','Простой профиля по SSH не подтверждён.','Новой попытки нет'],['Ожидание','Нет применимой прошлой пробы.','Устарело'],'Проверка AWG не выполнялась. Синтетический пример, сетевой отказ не зарегистрирован.']];
let hot=[];
presets.forEach(([id,label],j)=>{let b=document.createElement('button');b.textContent=id+' · '+label;
let i=j<5?data.findIndex(d=>d.working.at.startsWith(id)):5-j-1;
if(j<5&&i<0)throw Error(id);hot.push(i);b.onclick=()=>show(i);el('presets').append(b)});
function card(r,j){
let phase=j===1?'Рукопожатие '+fmt(r.handshake):'TCP '+fmt(r.tcp);
if(r.result==='plan')return ['По расписанию',r.display_at?'Последний успех в '+r.display_at:'В этом сеансе нет актуальной пробы.',r.valid_until?'Актуально до '+r.valid_until:'Нет результата'];
if(r.result==='agent')return ['Исход неясен',phase+'. Передано '+r.tx+' Б, принято '+r.rx+' Б.','HTTPS не подтверждён · '+r.completed];
if(r.result!=='ok')return ['Стадия неизвестна','Истёк срок проверки. Отправка не подтверждена.','Нет результата · '+r.completed];
return [r.events.includes('slow')?'Задержка · успех':'Обмен подтверждён',phase+'<br>HTTPS '+fmt(r.https),r.completed+' · актуально до '+r.valid_until]}
function show(i){
let d=data[i],q=extras[-i-1];el('seek').disabled=!d;if(d)el('seek').value=i;
el('clock').textContent=d?d.working.at:presets[4-i][0];el('index').textContent=d?(i+1)+' / 183':'отдельный пример';
[...el('presets').children].forEach((b,j)=>b.setAttribute('aria-pressed',hot[j]===i));
el('cards').innerHTML=keys.slice(0,3).map((k,j)=>{let [a,b,c]=d?card(d[k],j):q[j];return '<article style="--tone:'+colors[j]+'"><b>'+names[j]+'</b><h2>'+a+'</h2><p>'+b+'</p><small>'+c+'</small></article>'}).join('');
el('evidence').textContent=!d?q[3]:d['awg-new'].events.includes('slow')?'Подключение замедлилось, обмен подтверждён. Число повторных отправок неизвестно.':d['xray-new'].result==='agent'?'Внешний TCP установлен. Внутреннее согласование Xray неизвестно.':d['awg-new'].result==='plan'?'Плановое ожидание. Указано время предыдущих проб. Новые результаты не добавлены.':'Прямой HTTPS · '+fmt(d.direct.https)+'　/　Рабочий HTTPS · '+fmt(d.working.https);
draw(i)}
let lo=data[0].working.t-15,hi=data.at(-1).working.t+15,x=t=>160+815*(t-lo)/(hi-lo);
function draw(i){
let svg='<svg viewBox="0 0 995 365" role="img" aria-label="Время рукопожатия AWG и TCP других каналов">';
const line=(a,b,c,d,col,style='')=>'<line x1="'+a+'" y1="'+b+'" x2="'+c+'" y2="'+d+'" stroke="'+col+'" '+style+'/>',txt=(a,b,s,col='#a3bfca')=>'<text x="'+a+'" y="'+b+'" font-size="12" fill="'+col+'">'+s+'</text>';
for(let h=1;h<=9;h++){let t=Date.parse('2026-12-19T0'+h+':00:00+03:00')/1000;svg+=line(x(t),8,x(t),334,'#243846')+txt(x(t)-16,356,'0'+h+':00')}
if(i>=0){let a=x(data[i].working.t);svg+=line(a,8,a,334,'#88bfbc','stroke-width="2"')}
keys.forEach((k,j)=>{let base=81+j*84,y=v=>base-68*Math.log10(Math.max(10,v)/10)/3;
svg+=txt(0,base-38,['Working · TCP','AWG · handshake','Xray · TCP','Direct · TCP'][j],colors[j]);
for(let v of [10,100,1000,10000])svg+=line(160,y(v),975,y(v),'#29414c')+txt(117,y(v)+4,v);
let prev=null;
data.forEach((d,n)=>{let r=d[k],v=j===1?r.handshake:r.tcp;if(r.result==='plan')return;
if(!(v>0)){prev=null;return}let a=x(r.t),b=y(v),ok=r.result==='ok';
if(prev&&ok)svg+=line(...prev,a,b,colors[j],j===1||j===2?'stroke-dasharray="4 4" opacity=".38"':'opacity=".65"');
svg+='<circle cx="'+a+'" cy="'+b+'" r="'+(n===i||!ok?4.6:1.7)+'" stroke="'+colors[j]+'" fill="'+(ok?colors[j]:'#111f2a')+'"><title>'+r.at+' · '+fmt(v)+'</title></circle>';prev=ok?[a,b]:null})});
el('plot').innerHTML=svg+'</svg>';
el('plot').firstChild.onclick=e=>{let b=e.currentTarget.getBoundingClientRect(),t=lo+((e.clientX-b.left)*995/b.width-160)*(hi-lo)/815;show(data.reduce((a,d,n)=>Math.abs(d.working.t-t)<Math.abs(data[a].working.t-t)?n:a,0))}}
el('seek').oninput=e=>show(+e.target.value);show(hot[2])
</script></html>"""
Path("H07.html").write_text(page.replace("=DATA,", "="+payload+","),encoding="utf-8")
