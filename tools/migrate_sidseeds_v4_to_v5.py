"""One-shot lossless migration of a .sidseeds file from format v4 to v5 (adds TrueLoss=NaN per bucket/elite entry).
Usage: python migrate_sidseeds_v4_to_v5.py <in.sidseeds> <out.sidseeds>"""
import struct, sys

src, dst = sys.argv[1], sys.argv[2]
d = open(src, 'rb').read()
p = 0
out = bytearray()
NAN = struct.pack('<f', float('nan'))


def take(n):
    global p
    b = d[p:p + n]
    assert len(b) == n, 'truncated input'
    p += n
    return b


def u32():
    return struct.unpack('<I', take(4))[0]


def lstring():
    start = p
    n = 0
    shift = 0
    while True:
        b = take(1)[0]
        n |= (b & 0x7F) << shift
        shift += 7
        if not b & 0x80:
            break
    take(n)
    return d[start:p]


def copy_consumed_map():
    out.extend(struct.pack('<I', (cnt := u32())))
    for _ in range(cnt):
        out.extend(lstring())
        n = u32()
        out.extend(struct.pack('<I', n))
        out.extend(take(8 * n))


def convert_bucket_map():
    cnt = u32()
    out.extend(struct.pack('<I', cnt))
    for _ in range(cnt):
        out.extend(lstring())
        n = u32()
        out.extend(struct.pack('<I', n))
        for _ in range(n):
            out.extend(take(4 + 8 + 1 + 1))   # score, hash, isRm, consumed
            out.extend(NAN)                    # new: TrueLoss
            gl = u32(); out.extend(struct.pack('<I', gl)); out.extend(take(gl))
            fl = u32(); out.extend(struct.pack('<I', fl)); out.extend(take(fl))


assert take(4) == struct.pack('<I', 0x4B424643), 'bad magic'
assert u32() == 4, 'input must be v4'
out.extend(struct.pack('<I', 0x4B424643)); out.extend(struct.pack('<I', 5))
out.extend(take(8))                            # next seed offset
copy_consumed_map()
convert_bucket_map()
mc = u32(); out.extend(struct.pack('<I', mc))  # multi buckets: unchanged
for _ in range(mc):
    out.extend(lstring())
    n = u32(); out.extend(struct.pack('<I', n))
    for _ in range(n):
        out.extend(take(3 + 4 + 8))
        for _ in range(6):
            l = u32(); out.extend(struct.pack('<I', l)); out.extend(take(l))
copy_consumed_map()                            # consumed multi map has the same layout
convert_bucket_map()                           # elites
assert p == len(d), f'trailing bytes: {len(d) - p}'
open(dst, 'wb').write(out)
print(f'migrated {src} -> {dst}: {len(d)} -> {len(out)} bytes')
