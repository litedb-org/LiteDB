import sys,re,collections
lines=open(sys.argv[1]).read().splitlines()
b=next(i for i,l in enumerate(lines) if '__probe_begin__' in l)
e=next(i for i,l in enumerate(lines) if '__probe_end__' in l)
sl=lines[b+1:e]
open(sys.argv[2],'w').write("\n".join(sl))
c=collections.Counter()
for l in sl:
    m=re.match(r'^\d+\s+(?:<\.\.\. )?([a-z_0-9]+)[\( ]',l)
    if m and 'resumed' not in l: c[m.group(1)]+=1
n=int(sys.argv[3])
print(sys.argv[1].split('/')[-1], 'total/open', round(sum(c.values())/n,1))
for k,v in c.most_common(30): print(f"  {k:22s} {v/n:7.1f}")
