import struct, sys, re
d = open(sys.argv[1], "rb").read(); off = 24; lt = struct.unpack("<I", d[20:24])[0]
streams = {}
while off < len(d):
    ts, us, cl, ol = struct.unpack("<IIII", d[off:off+16]); off += 16; pkt = d[off:off+cl]; off += cl
    p = pkt[14:] if lt == 1 else pkt[16:] if lt == 113 else pkt
    ihl = (p[0] & 15) * 4; tcp = p[ihl:]; sp, dp = struct.unpack(">HH", tcp[:4]); th = (tcp[12] >> 4) * 4; pl = tcp[th:]
    if dp == 56392 and pl: streams.setdefault(sp, bytearray()).extend(pl)
def resp(b, i=0):
    if b[i:i+1] != b"*": return None, i
    j = b.index(b"\r\n", i); n = int(b[i+1:j]); i = j + 2; out = []
    for _ in range(n):
        j = b.index(b"\r\n", i); ln = int(b[i+1:j]); i = j + 2; out.append(bytes(b[i:i+ln])); i += ln + 2
    return out, i
for sp, b in streams.items():
    i = 0
    while i < len(b):
        try: cmd, j = resp(b, i)
        except Exception: break
        if cmd is None: break
        if cmd[0] in (b"EVALSHA", b"FCALL") and len(cmd) > 20:
            print(f"port {sp} {cmd[0].decode()} total {j-i} B, args {len(cmd)}")
            for k, a in enumerate(cmd): print(f"  {k:2d} {len(a):5d} {a[:60]!r}")
            sys.exit()
        i = j
