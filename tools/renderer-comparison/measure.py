"""Capture and compare presented camera versions for the WPF/D3D9 and native D3D11 viewers."""
import argparse
import bisect
import csv
import ctypes
import hashlib
import json
import math
import os
from pathlib import Path
import subprocess
import time

from measure_viewport import capture_view
from measure_presentmon import summarize as summarize_presentmon

repo=Path(__file__).resolve().parents[2]
phases=('orbit','pan','wheel')

def digest(path):
    sha=hashlib.sha256()
    with path.open('rb') as stream:
        for block in iter(lambda:stream.read(1024*1024),b''):sha.update(block)
    return sha.hexdigest()

def read_json(path):return json.loads(path.read_text(encoding='utf-8-sig'))
def write_json(path,value):path.write_text(json.dumps(value,indent=2),encoding='utf-8')

def metrics(folder,hz):
    meta=read_json(folder/'stamp.json');freq=meta['qpcHz'];result=[]
    with (folder/'stamp.csv').open() as f:frames=list(csv.DictReader(f))
    for phase in phases:
        span=read_json(folder/(phase+'.json'));a,b=span['start'],span['end'];seconds=(b-a)/freq
        with (folder/(phase+'-input.csv')).open() as f:events=list(csv.DictReader(f))
        tq=[int(x['qpc']) for x in events]; vv=[int(x['view']) for x in events]
        def input_at(t):
            i=bisect.bisect_right(tq,t)-1
            return vv[i] if i>=0 else span['firstView']
        rows=[r for r in frames if a<=int(r['presentQpc'])<=b]
        good=[r for r in rows if r['valid']=='1']
        changed=[r for i,r in enumerate(good) if i==0 or r['view']!=good[i-1]['view']]
        gaps=[(int(y['presentQpc'])-int(x['presentQpc']))*1000/freq for x,y in zip(changed,changed[1:])]
        if not gaps:raise ValueError(f'{folder}/{phase}: insufficient displayed camera IDs')
        q=sorted(gaps)
        def percentile(p):return q[math.ceil(p*len(q))-1]
        invalid=len(rows)-len(good);lost=sum(max(0,int(r['accumulatedFrames'])-1) for r in rows)
        large=sum(g>=2.5*1000/hz for g in gaps);one=100*sum(.5*1000/hz<=g<1.5*1000/hz for g in gaps)/len(gaps)
        repeat=sum(x['view']==y['view'] and input_at(int(x['presentQpc']))!=input_at(int(y['presentQpc'])) for x,y in zip(good,good[1:]))
        # Only an exact input-version match can give an event-to-desktop age. This
        # brackets command processing inside this process, excluding physical input and panel latency.
        by_view={}
        for e in events:
            by_view.setdefault(int(e['view']),e)
        ages=[]
        for r in changed:
            event=by_view.get(int(r['view']))
            if event and 'commandStartQpc' in event:
                observed=int(r['presentQpc']);lo=1000*(observed-int(event['qpc']))/freq
                hi=1000*(observed-int(event['commandStartQpc']))/freq
                if lo>=0:ages.append((lo,hi))
        def age(column,p):
            if not ages:return None
            return sorted(a[column] for a in ages)[math.ceil(len(ages)*p)-1]
        result.append(dict(backend=meta['backend'],phase=phase,seconds=seconds,input_packets_s=len(events)/seconds,
            logical_inputs_s=span['slots']/seconds,distinct_displayed_s=len(gaps)/seconds,p50_ms=percentile(.5),
            p95_ms=percentile(.95),p99_ms=percentile(.99),max_ms=max(gaps),one_refresh_percent=one,three_plus=large,
            repeated_with_new_input=repeat,observations=len(rows),invalid_samples=invalid,missed_images=lost,
            thresholds_observed=one>=99.5 and large==0 and repeat==0 and invalid==0 and lost==0,
            average_cpu_cores=span['cpuSeconds']/seconds,working_set_start_mib=span['workingSetStart']/2**20,
            working_set_end_mib=span['workingSetEnd']/2**20,
            matched_displayed_ids=len(ages),age_p50_lower_ms=age(0,.5),age_p50_upper_ms=age(1,.5),
            age_p95_lower_ms=age(0,.95),age_p95_upper_ms=age(1,.95),
            min_cut_count=span.get('minCutCount'),max_cut_count=span.get('maxCutCount'),last_cut_count=span.get('lastCutCount')))
    return result

def run(a,arm):
    folder=a.output.resolve()/arm;folder.mkdir(parents=True,exist_ok=False)
    fixture=a.fixture.resolve(strict=True);exe=a.exe.resolve(strict=True);capture=a.capture.resolve(strict=True)
    pm=a.presentmon.resolve(strict=True) if a.presentmon else None
    env={**os.environ,'MILLBEAM_VIEWER_D3D11':'1' if arm=='d3d11' else '0','MILLBEAM_D3D11_STAMP':'1'}
    native={p.name:digest(p) for p in exe.parent.glob('*.dll') if ('Gpu' in p.name or 'D3D11' in p.name or 'D3d11' in p.name)}
    write_json(folder/'manifest.json',dict(fixture=fixture.name,fixture_sha256=digest(fixture),exe_sha256=digest(exe),native=native,
        managed_sha256=digest(exe.with_suffix('.dll')),capture_sha256=digest(capture),presentmon_sha256=digest(pm) if pm else None,
        requested_backend=arm,refresh_hz=a.refresh_hz))
    proc=subprocess.Popen([str(exe),'--compare-renderers',str(folder),str(fixture),str(a.seconds)],env=env,cwd=exe.parent)
    children=[]; logs=[];pm_started=False
    pm_session=f'MillBeamCompare{proc.pid}'
    def wait_for(name,timeout):
        deadline=time.monotonic()+timeout
        while not (folder/name).exists():
            if (folder/'error.txt').exists():raise RuntimeError((folder/'error.txt').read_text())
            if proc.poll() is not None:raise RuntimeError(f'Benchmark exited early ({proc.returncode})')
            if time.monotonic()>deadline:raise TimeoutError(name)
            time.sleep(.08)
    try:
        wait_for('stamp.json',180)
        meta=read_json(folder/'stamp.json')
        assert meta['backend'].lower()==arm and meta['process']==proc.pid and meta['ShowRapids']
        assert meta['dpiX']==1 and meta['dpiY']==1,'Use 100% display scaling for the 2-pixel native stamp.'
        time.sleep(.35)
        capture_view(meta,folder/'settled-iso.png')
        limit=a.seconds*3+120;stamp_done=folder/'capture-done.txt'
        commands=[('stamp',[capture,meta['left'],meta['top'],2,4,limit,folder/'stamp.csv',folder/'capture-meta.txt',stamp_done])]
        if pm:commands.append(('presentmon',[pm,'--process_id',proc.pid,'--output_file',folder/'present.csv','--session_name',pm_session,'--no_console_stats','--timed',limit,'--terminate_after_timed']))
        for name,cmd in commands:
            log=(folder/(name+'.log')).open('wb');logs.append(log)
            children.append(subprocess.Popen(list(map(str,cmd)),stdout=log,stderr=log,creationflags=subprocess.CREATE_NO_WINDOW))
            if name=='presentmon':pm_started=True
        time.sleep(.8)
        if any(c.poll() is not None for c in children): raise RuntimeError('Observer startup failed; inspect logs.')
        (folder/'ready.txt').touch()
        print(f"{arm}: {meta['width']}x{meta['height']}, {meta['cuts']} cuts; starting",flush=True)
        wait_for('complete.json',limit)
        stamp_done.touch()
        if pm:subprocess.run([str(pm),'--session_name',pm_session,'--terminate_existing_session'],capture_output=True,timeout=8)
        for child in children:child.wait(timeout=15)
        if children[0].returncode!=0:raise RuntimeError('Stamp capture failed; inspect stamp.log')
        (folder/'observers-stopped.txt').touch()
        if proc.wait(timeout=20)!=0: raise RuntimeError('Application did not finish cleanly.')
        summaries=metrics(folder,a.refresh_hz)
        write_json(folder/'presentmon-summary.json',summarize_presentmon(folder))
        write_json(folder/'metrics.json',summaries)
        for s in summaries:print(arm,s['phase'],round(s['distinct_displayed_s'],1),'distinct/s, p95',round(s['p95_ms'],2),'ms',flush=True)
    finally:
        (folder/'capture-done.txt').touch();(folder/'observers-stopped.txt').touch()
        if pm_started and children[-1].poll() is None:
            subprocess.run([str(pm),'--session_name',pm_session,'--terminate_existing_session'],capture_output=True,timeout=8)
        for child in [*children,proc]:
            if child.poll() is None:
                try:child.wait(timeout=1)
                except subprocess.TimeoutExpired:child.terminate();child.wait(timeout=5)
        for log in logs:log.close()

def main():
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument('--exe',required=True,type=Path);p.add_argument('--fixture',required=True,type=Path);p.add_argument('--output',required=True,type=Path)
    p.add_argument('--arm',choices=['d3d9','d3d11','both'],default='both');p.add_argument('--seconds',type=int,default=15)
    p.add_argument('--refresh-hz',type=float,default=240)
    p.add_argument('--capture',type=Path,default=repo/'ui-test-results/high-refresh-20261012/capture/CaptureStamp.exe')
    p.add_argument('--presentmon',type=Path,default=repo/'ui-test-results/review-20261012/PresentMon.exe')
    a=p.parse_args()
    if not 1<=a.seconds<=600 or not 1<=a.refresh_hz<=1000:p.error('Invalid duration or refresh rate.')
    ctypes.windll.user32.SetProcessDpiAwarenessContext(ctypes.c_void_p(-4))
    for arm in (('d3d9','d3d11') if a.arm=='both' else (a.arm,)):run(a,arm)
    if all((a.output/arm/'metrics.json').is_file() for arm in ('d3d9','d3d11')):
        from measure_compare import compare
        compare(a.output)

if __name__=='__main__':main()
