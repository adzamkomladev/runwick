"""Sample writer CPU and runnable delay. Start with the PID of a fresh diagnostic process."""
from pathlib import Path
import sys,time,csv
p=Path('/proc')/sys.argv[1]/'task'
writer=csv.writer(sys.stdout,lineterminator='\n')
writer.writerow(('atNs','tid','name','cpuNs','runnableNs','slices','cpuPressureUs','ioPressureUs'))
def pressure(name):
    return int((Path('/proc/pressure')/name).read_text().splitlines()[0].split('total=')[1])
tid=None
log=Path(sys.argv[2])
while p.exists():
    if tid is None:
        tid=next((x.split('=')[1] for x in log.read_text().splitlines() if x.startswith('sqliteWriterTid=')),None)
        if tid is None:
            time.sleep(.025)
            continue
    try:
        f=p/tid
        stat=(f/'schedstat').read_text().strip().split()
        writer.writerow((time.monotonic_ns(),tid,(f/'comm').read_text().strip(),*stat,pressure('cpu'),pressure('io')))
    except (ProcessLookupError,FileNotFoundError):
        break
    time.sleep(.25)
