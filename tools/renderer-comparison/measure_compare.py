"""Validate matching rendered inputs and summarize two measured arms from a benchmark directory."""
import argparse
import csv
import itertools
import json
import math
from pathlib import Path

def read(path):
    return json.loads(path.read_text(encoding='utf-8-sig'))

def compare(folder):
    folder=Path(folder)
    arms=[folder/'d3d9',folder/'d3d11']
    metadata=[read(a/'stamp.json') for a in arms]
    manifests=[read(a/'manifest.json') for a in arms]
    payload={}
    def match(key,source):return source[0].get(key)==source[1].get(key)
    geometry={k:match(k,metadata) for k in ['width','height','cuts','rapids','boundsMin','boundsMax','ShowRapids','ColorByZ','dpiX','dpiY']}
    source={k:match(k,manifests) for k in ['fixture_sha256','managed_sha256','exe_sha256','native','capture_sha256','refresh_hz']}
    fields='cx cy cz rx ry rz ux uy uz scale panX panY width height'.split()
    bounds=list(itertools.product(*zip(metadata[0]['boundsMin'],metadata[0]['boundsMax'])))
    def projection(corner,camera):
        rel=[corner[i]-camera[i] for i in range(3)]
        return (camera[12]/2+camera[10]+camera[9]*sum(rel[i]*camera[i+3] for i in range(3)),
                camera[13]/2+camera[11]-camera[9]*sum(rel[i]*camera[i+6] for i in range(3)))
    def delta(c0,c1):
        if c0==c1:return 0
        return max(math.dist(projection(c,c0),projection(c,c1)) for c in bounds)
    static_error=delta(metadata[0]['Camera'],metadata[1]['Camera'])
    payload.update(geometry=geometry,source=source,settled_max_projection_difference_px=static_error,
                   settled_stamps=[read(a/'settled-stamp.json') if (a/'settled-stamp.json').is_file() else None for a in arms])
    checks=[];timing=[]
    metrics=[read(a/'metrics.json') for a in arms]
    for phase in ('orbit','pan','wheel'):
        cameras=[];counts=[];spans=[]
        for arm in arms:
            with (arm/(phase+'-input.csv')).open() as f:events=list(csv.DictReader(f))
            cameras.append({int(e['slot']):[float(e[k]) for k in fields] for e in events})
            to_slot={int(e['view']):int(e['slot']) for e in events}
            observed={}
            for e in events:
                s=to_slot.get(int(e.get('publishedView',-1)))
                if s is not None:observed[s]=int(e['presentedCuts'])
            counts.append(observed)
            spans.append(read(arm/(phase+'.json')))
        shared=cameras[0].keys()&cameras[1].keys()
        differences=[delta(cameras[0][s],cameras[1][s]) for s in shared]
        shared_cuts=counts[0].keys()&counts[1].keys()
        checks.append(dict(gesture=phase,same_nominal_slots=spans[0]['slots']==spans[1]['slots'],common_sampled_slots=len(shared),
            differing_cameras_over_0_001_px=sum(d>.001 for d in differences),
            max_common_camera_difference_px=max(differences,default=None),
            final_camera_difference_px=delta(spans[0]['finalCamera'],spans[1]['finalCamera']),
            common_published_slots_with_cut_counts=len(shared_cuts),
            slots_with_different_published_cut_counts=sum(counts[0][s]!=counts[1][s] for s in shared_cuts)))
        one,two=[next(m for m in arm if m['phase']==phase) for arm in metrics]
        timing.append(dict(phase=phase,d3d9_displayed_s=one['distinct_displayed_s'],d3d11_displayed_s=two['distinct_displayed_s'],
            d3d9_p95_ms=one['p95_ms'],d3d11_p95_ms=two['p95_ms'],
            d3d9_one_refresh_percent=one['one_refresh_percent'],d3d11_one_refresh_percent=two['one_refresh_percent'],
            d3d9_cpu_cores=one['average_cpu_cores'],d3d11_cpu_cores=two['average_cpu_cores']))
    payload['phases']=checks
    payload['camera_and_workload_match']=all(geometry.values()) and all(source.values()) and static_error<=.001 and all(
        c['same_nominal_slots'] and c['common_sampled_slots'] and c['differing_cameras_over_0_001_px']==0 and c['final_camera_difference_px']<=.001 for c in checks)
    (folder/'paired-checks.json').write_text(json.dumps(payload,indent=2),encoding='utf-8')
    with (folder/'paired-phases.csv').open('w',newline='') as stream:
        writer=csv.DictWriter(stream,fieldnames=list(timing[0]));writer.writeheader();writer.writerows(timing)
    print('Camera/input/settings match:',bool(payload['camera_and_workload_match']),'— see',folder/'paired-checks.json')

if __name__=='__main__':
    p=argparse.ArgumentParser(description=__doc__);p.add_argument('folder',type=Path)
    compare(p.parse_args().folder)
