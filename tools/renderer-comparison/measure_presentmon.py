"""Report PresentMon results per swap chain, including missing process traces."""
import argparse
import csv
import json
import math
from collections import defaultdict
from pathlib import Path

def positive_percentile(rows, column, fraction):
    values=[]
    for row in rows:
        try:
            value=float(row.get(column, ''))
        except (TypeError, ValueError):
            continue
        if math.isfinite(value) and value>0:
            values.append(value)
    if not values:
        return None
    values.sort()
    return values[math.ceil(len(values)*fraction)-1]

def summarize(folder):
    folder=Path(folder)
    path=folder/'present.csv'
    if not path.is_file():
        return dict(rows=0,pids=[],presentationModes=[],swapChains=[])
    groups=defaultdict(list)
    pids=set()
    modes=set()
    with path.open(encoding='utf-8-sig',newline='') as stream:
        for event in csv.DictReader(stream):
            pid=event.get('ProcessID')
            if pid:
                pids.add(pid)
            mode=event.get('PresentMode','')
            modes.add(mode)
            groups[(event.get('SwapChainAddress',''),event.get('PresentRuntime',''),mode)].append(event)
    counts=[]
    for (address,runtime,mode),rows in groups.items():
        displayed=sum(r.get('MsUntilDisplayed','') not in ('','NA') for r in rows)
        counts.append(dict(address=address,presentRuntime=runtime,presentMode=mode,rows=len(rows),
            rowsWithDisplayLatency=displayed,
            displayChangePositiveP50Ms=positive_percentile(rows,'MsBetweenDisplayChange',.5),
            displayChangePositiveP95Ms=positive_percentile(rows,'MsBetweenDisplayChange',.95),
            gpuTimePositiveP95Ms=positive_percentile(rows,'MsGPUTime',.95)))
    return dict(rows=sum(len(rows) for rows in groups.values()),pids=sorted(pids),
                presentationModes=sorted(modes),swapChains=counts)

if __name__=='__main__':
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('arm',type=Path)
    args=parser.parse_args()
    print(json.dumps(summarize(args.arm),indent=2))
