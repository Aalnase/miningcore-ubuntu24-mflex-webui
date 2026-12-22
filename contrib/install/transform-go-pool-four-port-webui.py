#!/usr/bin/env python3
"""Transform the deployed GO-POOLMINING WebUI for the DGB four-port pilot.

The transform is intentionally fail-closed: every expected source fragment must
match exactly once. It never hardcodes public port numbers; the generator reads
Miningcore's /api/pools/{poolId}/mining-profile response.
"""

from __future__ import annotations

import argparse
import re
from pathlib import Path

MARKER = "go-pool-four-port-dgb-pilot-v1"


def replace_once(text: str, old: str, new: str, label: str) -> str:
    count = text.count(old)
    if count != 1:
        raise SystemExit(f"{label}: expected exactly one match, found {count}")
    return text.replace(old, new, 1)


def replace_exact(text: str, old: str, new: str, expected: int, label: str) -> str:
    count = text.count(old)
    if count != expected:
        raise SystemExit(f"{label}: expected exactly {expected} matches, found {count}")
    return text.replace(old, new)


def regex_once(text: str, pattern: str, replacement: str, label: str) -> str:
    result, count = re.subn(pattern, replacement, text, count=1, flags=re.S)
    if count != 1:
        raise SystemExit(f"{label}: expected exactly one match, found {count}")
    return result


def transform(text: str) -> str:
    if MARKER in text:
        raise SystemExit("input already contains the DGB four-port pilot marker")

    css = r'''
/* go-pool-four-port-dgb-pilot-v1 */
.generatorModes,.transportModes{display:grid;grid-template-columns:repeat(3,minmax(0,1fr));gap:12px}.modeCard,.transportCard{position:relative;text-align:left;border:1px solid #2c4266;border-radius:16px;background:#08172b;color:var(--text);padding:16px;cursor:pointer;min-height:154px}.modeCard b,.transportCard b{display:block;font-size:1rem;margin-bottom:7px}.modeCard small,.transportCard small{display:block;color:var(--muted);line-height:1.45}.modeCard.active,.transportCard.active{border-color:var(--accent);box-shadow:0 0 0 2px #34d39933;background:linear-gradient(180deg,#12342f,#0a1c2c)}.modeBadge{display:inline-flex;margin:0 6px 8px 0;border-radius:999px;padding:4px 8px;font-size:.68rem;font-weight:900;letter-spacing:.06em;background:#34d39922;color:#a7f3d0;border:1px solid #34d39966}.modeBadge.best{background:#fbbf2420;color:#fde68a;border-color:#fbbf2466}.genStatusGrid{display:grid;grid-template-columns:repeat(4,minmax(0,1fr));gap:9px;margin-bottom:14px}.genStatusGrid>div{border:1px solid #29405f;border-radius:12px;padding:10px;background:#071427}.genStatusGrid span{display:block;color:var(--muted);font-size:.72rem;text-transform:uppercase;letter-spacing:.06em}.genStatusGrid b{display:block;margin-top:5px;overflow-wrap:anywhere}.expertWarning{border:1px solid #fbbf2466;background:#fbbf2415;border-radius:14px;padding:14px;margin-bottom:12px;color:#fde68a;white-space:pre-line}.pilotNotice{border-left:3px solid var(--accent);padding:10px 12px;background:#34d39912;color:var(--muted);margin-top:10px}.genActions{flex-wrap:wrap}@media(max-width:900px){.generatorModes,.transportModes{grid-template-columns:1fr}.genStatusGrid{grid-template-columns:repeat(2,minmax(0,1fr))}}@media(max-width:520px){.genStatusGrid{grid-template-columns:1fr}.modeCard,.transportCard{min-height:0}.modeBadge{white-space:normal}}
'''
    css += r'''
.settingsGenerator>.genForm{display:block}.settingsGenerator>.genForm>.genGrid{grid-template-columns:repeat(2,minmax(0,1fr))}.settingsGenerator>.genForm>h3{margin:22px 0 12px}.transportModes{grid-template-columns:repeat(2,minmax(0,1fr))}@media(max-width:900px){.transportModes{grid-template-columns:1fr}}@media(max-width:640px){.settingsGenerator>.genForm>.genGrid{grid-template-columns:1fr}}
'''
    text = replace_once(text, "</style>", css + "</style>", "append generator CSS")

    generator_html = r'''<section class="card settingsGenerator" id="minerSettingsGenerator" data-model="go-pool-four-port-dgb-pilot-v1"><div class="generatorHead"><div><span class="genBadge">Miner Settings Generator</span><h2>Generate your mining setup</h2><p>The backend selects one validated listener from your coin, device, hashrate and transport.</p></div><button class="btn" onclick="copyGenerator('all')">Copy all</button></div><div class="genForm"><div class="genGrid"><div class="genField"><label>Coin</label><select id="genPool" onchange="renderSettingsGenerator(true)"></select></div><div class="genField"><label>Device / preset</label><select id="genDevice" onchange="setGenDevice(this.value)"><option value="unknown">Unknown device</option><option value="nerdqaxe">NerdQaxe / AxeOS (Legacy TCP)</option><option value="asic">Standard SHA256 ASIC (Legacy TCP)</option><option value="braiins">Braiins OS (TLS)</option><option value="rental">Rental preset (High-End TLS)</option></select></div><div class="genField"><label>Miner hashrate</label><div class="genHashRow"><input id="genHashrate" type="number" min="0" step="0.001" value="5.712" oninput="renderSettingsGenerator(true)"><select id="genHashUnit" onchange="renderSettingsGenerator(true)"><option value="GH">GH/s</option><option value="TH" selected>TH/s</option><option value="PH">PH/s</option></select></div></div><div class="genField"><label>Worker name</label><input id="genWorker" value="worker1" oninput="renderSettingsGenerator(true)" placeholder="worker1"></div><div class="genField wide"><label>Wallet address / username</label><input id="genWallet" oninput="renderSettingsGenerator(true)" placeholder="Your wallet address"></div></div><h3>Difficulty mode</h3><div class="generatorModes"><button type="button" class="modeCard" id="genModeStarter" onclick="setGenMode('starter')"><b>STARTER — AUTOMATIC</b><small>No setup knowledge required. The pool determines and adjusts your difficulty automatically after connection.</small><small>May require a short calibration period after connecting.</small></button><button type="button" class="modeCard active" id="genModePro" onclick="setGenMode('pro')"><span class="modeBadge">RECOMMENDED</span><span class="modeBadge best">BEST CHOICE</span><b>PRO — SMART START</b><small>Starts immediately with an optimized difficulty calculated for your miner. VarDiff remains active and automatically adapts to real performance.</small></button><button type="button" class="modeCard" id="genModeExpert" onclick="setGenMode('expert')"><b>EXPERT — FIXED CONTROL</b><small>Locks the calculated difficulty and disables automatic adjustment. Intended for stable, continuously monitored miners.</small><small>Fixed difficulty does not increase hashrate, rewards or block probability.</small></button></div><h3>Transport</h3><div class="transportModes"><button type="button" class="transportCard active" id="genTransportTls" onclick="setGenTransport('tls',true)"><b>Secure TLS — Recommended</b><small>Publicly trusted certificate. TLS 1.2 or TLS 1.3.</small></button><button type="button" class="transportCard" id="genTransportTcp" onclick="setGenTransport('tcp',true)"><b>Legacy TCP — Compatibility</b><small>Use only when the miner firmware does not support Stratum over TLS.</small></button></div><div class="genResult" id="genResult">Loading generator…</div></div></section>'''
    text = regex_once(
        text,
        r'<section class="card settingsGenerator" id="minerSettingsGenerator">.*?</section>(?=<section class="card bchMergeCard")',
        generator_html,
        "replace generator HTML",
    )

    text = replace_once(
        text,
        "const state={pool:null, pools:[], selectedPoolId:",
        "const state={pool:null, pools:[], miningProfiles:{}, selectedPoolId:",
        "add profile state",
    )
    text = replace_once(
        text,
        "state.pools=poolsResp.pools||[]; if(!state.pools.some",
        "state.pools=poolsResp.pools||[]; const profileRows=await Promise.all(state.pools.map(async p=>[p.id,await get(`pools/${p.id}/mining-profile`).catch(()=>null)])); state.miningProfiles=Object.fromEntries(profileRows.filter(([,v])=>v)); if(!state.pools.some",
        "load backend profiles",
    )

    text = replace_once(
        text,
        "const portGuide=(p=state.pool)=>{const cards=sortedPorts(p).map(([pt,c])=>`<div class=\"portTile\"><div class=\"portTop\"><span class=\"portClass\">${portClass(c.name)}</span><span class=\"portNum\">:${esc(pt)}</span></div><div class=\"portUse\">${portUse(c.name)}</div><span class=\"portUrl\">stratum+tcp://eu.go-poolmining.com:${esc(pt)}</span><div class=\"portMeta\"><div><span>START DIFF</span><b>${difficulty(c.difficulty)}</b></div><div><span>VARDIFF</span><b>${c.varDiff?`${difficulty(c.varDiff.minDiff)}–${difficulty(c.varDiff.maxDiff)}`:'—'}</b></div></div></div>`).join(''); return `<div class=\"portGrid\">${cards}</div><div class=\"diffHint\"><b>Advanced difficulty is optional:</b> leave password as <span class=\"mono good\">x</span> for normal VarDiff. If you need manual control, use <span class=\"mono good\">d=&lt;DIFF&gt;</span> for fixed difficulty or <span class=\"mono good\">sd=&lt;DIFF&gt;</span> for start difficulty only. A plain number alone is just a password, not a difficulty setting.</div>`};",
        "const portGuide=()=>`<div class=\"pilotNotice\"><b>Generator-managed connection:</b> enter your coin, device and hashrate above. Only the selected listener is shown. This is a UX choice, not a security control.</div>`;",
        "remove public port guide",
    )

    text = replace_once(
        text,
        "stat('Connect ports',portGuide(p),'choose Micro / Low / Mid / High by hashrate','portGuideCard')",
        "stat('Connection setup',portGuide(p),'the generator selects one listener','portGuideCard')",
        "replace selected-pool port card",
    )
    text = replace_once(
        text,
        "['Default Stratum',`<span class=\"mono\">eu.go-poolmining.com:${esc(firstPort(p))}</span>`],['Port classes','Micro / Low / Mid / High'],['Fixed diff','<span class=\"mono\">d=DIFF</span>'],['Target time','10s per share target']",
        "['Connection setup','Use the Miner Settings Generator'],['Difficulty controls','<span class=\"mono\">x / sd=DIFF / d=DIFF</span>'],['DGB target','≈0.0959 shares/s · ≈10.43 seconds']",
        "remove network port list",
    )
    text = replace_exact(
        text,
        "${esc(p.coin?.name||p.id)} · :${esc(firstPort(p))}",
        "${esc(p.coin?.name||p.id)}",
        2,
        "remove selector port",
    )
    text = regex_once(
        text,
        r",\['Default Stratum',r=>`<span class=\"mono stratumFull\">.*?</span>`\]",
        "",
        "remove home stratum column",
    )

    generator_logic = r'''let genMode='pro'; let genTransport='tls'; let genTransportTouched=false; let lastGeneratorSnapshot=null; let genRenderSeq=0;
    function setGenMode(mode){genMode=mode; renderSettingsGenerator(true)}
    function setGenTransport(mode,touched=false){genTransport=mode; if(touched)genTransportTouched=true; renderSettingsGenerator(true)}
    function setGenDevice(device){if(device==='nerdqaxe'){$('genHashrate').value='5.712';$('genHashUnit').value='TH';genTransport='tcp'}else if(device==='asic'){genTransport='tcp'}else if(device==='braiins'){genTransport='tls'}else if(device==='rental'){$('genHashrate').value='100';$('genHashUnit').value='TH';genTransport='tls'}else if(!genTransportTouched){genTransport='tls'} renderSettingsGenerator(true)}
    function genSelectedPool(){const id=$('genPool')?.value||activePoolId(); return (state.pools||[]).find(p=>p.id===id)||state.pool||{} }
    function genProfile(p=genSelectedPool()){return state.miningProfiles?.[p.id]||null}
    function genHashrateInProfileUnit(profile){const raw=Number($('genHashrate')?.value||0), unit=$('genHashUnit')?.value||'TH', scales={GH:1e9,TH:1e12,PH:1e15}; if(!Number.isFinite(raw)||raw<=0||!profile)return 0; return raw*scales[unit]/Number(profile.hashrateUnitScale||1)}
    function genEndpoint(profile,klass,tls){return (profile?.endpoints||[]).find(e=>(e.connectionClass||e.class)===klass&&Boolean(e.tls)===tls)}
    function generatorText(){const p=genSelectedPool(), profile=genProfile(p), sym=tickerAlias(p.coin?.symbol||p.id||'COIN'), wallet=($('genWallet')?.value||'').trim()||`YOUR_${sym}_WALLET_ADDRESS`, worker=($('genWorker')?.value||'').trim(), user=worker?`${wallet}.${worker}`:wallet; if(!profile)return {unavailable:true,p,sym,user,full:`${sym}: validated four-port profile not enabled`}; const rate=genHashrateInProfileUnit(profile), device=$('genDevice')?.value||'unknown', klass=device==='rental'||rate>=Number(profile.highEndThreshold)?'high-end':'normal', tls=genTransport==='tls', endpoint=genEndpoint(profile,klass,tls); if(!endpoint)return {unavailable:true,p,sym,user,full:`${sym}: selected listener is unavailable`}; const diff=Math.max(Number(endpoint.minDiff||1),Math.round(rate*Number(profile.difficultyFactor))), pass=genMode==='starter'?'x':genMode==='expert'?`d=${diff}`:`sd=${diff}`, scheme=tls?'stratum+ssl':'stratum+tcp', url=`${scheme}://${(profile.publicHost||profile.host)}:${endpoint.port}`, hashes=rate*Number(profile.hashrateUnitScale), sharesPerSecond=diff>0?hashes/(diff*4294967296):0, interval=sharesPerSecond>0?1/sharesPerSecond:0, cli=`-o ${url} -u ${user} -p ${pass}`, transport=tls?'Secure TLS':'Legacy TCP', klassLabel=klass==='high-end'?'High-End / Rental':'Normal Miner', full=`Coin: ${sym}\nAlgorithm: ${profile.algorithm}\nClass: ${klassLabel}\nTransport: ${transport}\nDifficulty: ${diff}\nExpected shares/s: ${sharesPerSecond.toFixed(4)}\nExpected share interval: ${interval.toFixed(2)} seconds\nHost: ${(profile.publicHost||profile.host)}\nPort: ${endpoint.port}\nURL: ${url}\nUsername: ${user}\nPassword: ${pass}\nCommand: ${cli}`; return {p,profile,host:(profile.publicHost||profile.host),sym,user,klass,klassLabel,tls,transport,endpoint,diff,pass,url,cli,sharesPerSecond,interval,full}}

    async function refreshNmcBchConversion'''
    text = regex_once(
        text,
        r"let genMode='auto';.*?async function refreshNmcBchConversion",
        generator_logic,
        "replace generator calculations",
    )

    render_logic = r'''function renderSettingsGenerator(userChanged=false){const sel=$('genPool'); if(!sel||!$('genResult'))return; const pools=state.pools||[]; const opts=pools.map(p=>`<option value="${esc(p.id)}">${esc(tickerAlias(p.coin?.symbol||p.id))} · ${esc(p.coin?.name||p.id)}</option>`).join(''); if(sel.innerHTML!==opts)sel.innerHTML=opts; if(!userChanged&&pools.some(p=>p.id===activePoolId()))sel.value=activePoolId(); if(!sel.value&&activePoolId())sel.value=activePoolId(); ['Starter','Pro','Expert'].forEach(x=>{$(`genMode${x}`)?.classList.toggle('active',genMode===x.toLowerCase())}); $('genTransportTls')?.classList.toggle('active',genTransport==='tls'); $('genTransportTcp')?.classList.toggle('active',genTransport==='tcp'); const g=generatorText(),seq=++genRenderSeq; if(g.unavailable){$('genResult').innerHTML=`<div class="pilotNotice"><b>DGB pilot:</b> the generator-driven four-port profile is currently enabled only for validated pools. ${esc(g.sym)} remains on its existing production model until its algorithm-specific factor is approved.</div>`;return} const snap={sym:g.sym,klass:g.klass,transport:g.transport,port:g.endpoint.port,pass:g.pass,url:g.url,user:g.user,cli:g.cli}; const changed=k=>userChanged&&lastGeneratorSnapshot&&lastGeneratorSnapshot[k]!==snap[k]?' genChanged':''; $('genResult').innerHTML=`<div class="genStatusGrid"><div class="${changed('sym')}"><span>Coin</span><b>${esc(g.sym)}</b></div><div><span>Algorithm</span><b>${esc(g.profile.algorithm)}</b></div><div class="${changed('klass')}"><span>Class</span><b>${esc(g.klassLabel)}</b></div><div class="${changed('transport')}"><span>Transport</span><b>${esc(g.transport)}</b></div><div><span>Calculated difficulty</span><b>${esc(g.diff)}</b></div><div><span>Expected shares/s</span><b>${esc(g.sharesPerSecond.toFixed(4))}</b></div><div><span>Share interval</span><b>${esc(g.interval.toFixed(2))} seconds</b></div><div class="${changed('port')}"><span>Selected port</span><b>:${esc(g.endpoint.port)}</b></div></div><div class="genLines"><div class="genLine"><span>Hostname</span><code>${esc(g.host)}</code></div><div class="genLine${changed('url')}"><span>Stratum URL</span><code>${esc(g.url)}</code></div><div class="genLine${changed('user')}"><span>Username</span><code>${esc(g.user)}</code></div><div class="genLine${changed('pass')}"><span>Password</span><code>${esc(g.pass)}</code></div><div class="genLine${changed('cli')}"><span>Miner command</span><code>${esc(g.cli)}</code></div></div><div class="genActions"><button class="btn primary" onclick="copyGenerator('all')">Copy all</button><button class="btn" onclick="copyGenerator('url')">Copy URL</button><button class="btn" onclick="copyGenerator('username')">Copy username</button><button class="btn" onclick="copyGenerator('password')">Copy password</button><button class="btn" onclick="copyGenerator('command')">Copy command</button></div><div class="genNote"><b>${genMode==='starter'?'Starter calibration':genMode==='pro'?'Best choice':'Fixed control'}:</b> ${genMode==='starter'?'The pool begins at the selected port difficulty and automatically calibrates VarDiff.':genMode==='pro'?'The calculated sd= value is applied immediately and VarDiff remains active.':'The d= value stays fixed. It does not increase hashrate, rewards or block probability.'} High-End listeners isolate rental startup floods; they do not create more hashrate, rewards or block probability.</div>`; lastGeneratorSnapshot=snap; setTimeout(()=>{if(genRenderSeq===seq)document.querySelectorAll('#genResult .genChanged').forEach(el=>el.classList.remove('genChanged'))},1150)}
    async function copyGenerator(which='all'){const g=generatorText(); if(g.unavailable)return; const values={all:g.full,url:g.url,username:g.user,password:g.pass,command:g.cli}; await navigator.clipboard?.writeText(values[which]||g.full).catch(()=>{}); if($('copyFlash')){$('copyFlash').classList.add('show');setTimeout(()=>$('copyFlash').classList.remove('show'),1300)}}'''
    text = regex_once(
        text,
        r"function renderSettingsGenerator\(userChanged=false\).*?async function copyGenerator\(which='all'\).*?\}\}",
        render_logic,
        "replace generator renderer",
    )

    text = replace_once(
        text,
        "$('workerStats').innerHTML=table([",
        "const expertWarnings=workers.filter(w=>w.fixedDifficultyWarning).map(w=>`<div class=\"expertWarning\"><b>${esc(w.name||'default')}</b>\n${esc(w.fixedDifficultyWarning)}${w.recommendedSmartStart?`\n<button class=\"btn\" onclick=\"navigator.clipboard?.writeText('${esc(w.recommendedSmartStart)}')\">Copy ${esc(w.recommendedSmartStart)}</button>`:''}</div>`).join(''); $('workerStats').innerHTML=expertWarnings+table([",
        "render expert warnings",
    )
    text = replace_once(
        text,
        "['Shares/sec',r=>sps(r.sharesPerSecond)],['Connections'",
        "['Momentary shares/sec',r=>sps(r.currentSharesPerSecond??r.sharesPerSecond)],['Smoothed shares/sec',r=>sps(r.smoothedSharesPerSecond)],['Expected shares/sec',r=>sps(r.expectedSharesPerSecond)],['Difficulty mode',r=>esc(r.difficultyMode||'—')],['Current difficulty',r=>difficulty(r.currentDifficulty)],['Recommended',r=>r.recommendedSmartStart?`<code>${esc(r.recommendedSmartStart)}</code>`:'—'],['Connections'",
        "add worker difficulty fields",
    )

    return text


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("source")
    parser.add_argument("output")
    args = parser.parse_args()
    source = Path(args.source)
    output = Path(args.output)
    result = transform(source.read_text(encoding="utf-8"))
    output.write_text(result, encoding="utf-8")
    print(output)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
