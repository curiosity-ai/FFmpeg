#!/usr/bin/env python3
"""Lists the places of the translated C files where C and the C# that c2cs.py writes could mean different things.

usage: check.py [-c class,...] [module ...]      no module = all; one line per place: class, file:line, function, code

It reports candidates, not errors: each was compared with the C code when it first appeared. Classes:
  ignored   argument with a side effect in a macro that the translation drops (av_log, av_assert, ...)
  sizeof    size of a structure or pointer (1 in C#) anywhere else than in an allocation, memset, memcpy or element count of that type
  offsetof  offsetof outside of option tables (0 in C#)
  twice     FFMIN/FFMAX like expression whose operands have side effects: C evaluates the winner twice
  elvis     a ?: b with side effects in b (always evaluated in C#)
  byvalue   structure passed by value and changed by the callee (a reference in C#)
  order     several arguments or operands with side effects: gcc evaluates arguments from right to left, C# from left to right
  compound  x op= f() where f may change x: gcc calls f first, C# reads x first
  bitfield  store into a bit field of a value that is not obviously small enough (C# fields have the full width)
  static    static local variable that is changed (per instance in C#)
  address   pointer converted to an integer (the offset in C#)
  floatint  conversion of a floating point value to an unsigned or 64-bit integer (saturates in C#)
  fill      memset of structures or pointers with something else than 0
  arch      #if that depends on the processor or the compiler
"""
import multiprocessing, os, re, sys
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import c2cs
from c2cs import MODULES, ROOT, TU, Module, strip, noparen, walk, body, params, flat, scalar, ALLOC

IGNORED = r'\b(av_assert[012]|av_log(?:_once)?|avpriv_request_sample|avpriv_report_missing_feature|ff_dlog|ff_tlog|av_assert)\s*\('
PURE = set('''sizeof FFMIN FFMAX FFABS AV_RL32 AV_RB32 AV_RL16 AV_RB16 AV_RL24 AV_RB24 AV_RB64 AV_RL64 MKTAG AV_STRINGIFY UINT64_C FFMIN3 FFMAX3 FF_ARRAY_ELEMS FF_ARG_GUID strlen isnan av_err2str av_fourcc2str av_ts2str av_q2d
    avio_tell get_bits_left get_bits_count show_bits put_bits_count put_bits_left put_bytes_count put_bytes_left av_popcount av_popcount64 av_bswap32 av_bswap16 av_be2ne32 av_le2ne32 avcodec_get_name avcodec_descriptor_get
    av_get_media_type_string av_get_pix_fmt_name av_get_sample_fmt_name av_get_packed_sample_fmt bytestream2_get_bytes_left bytestream2_tell bytestream2_size bytestream2_tell_p bytestream2_get_bytes_left_p bytestream2_get_eof
    bytestream2_peek_byte bytestream2_peek_be32 bytestream2_peek_le32 av_image_check_size'''.split())
NOEFFECT = PURE | set('''av_clip av_clip_uint8 av_clip_int8 av_clip_int16 av_clip_uint16 av_clip_uintp2 av_clip_intp2 av_clipl_int32 av_clipf av_clipd av_clip64 av_log2 av_log2_16bit av_ceil_log2 abs labs fabs fabsf sqrt sqrtf sin cos sinf cosf pow powf exp expf
    log logf log10 log2 log2f exp2f floor floorf ceil ceilf lrint lrintf llrint llrintf rint rintf round roundf lroundf atan atan2 tan av_rescale av_rescale_rnd av_rescale_q av_gcd av_mul_q av_div_q av_make_q av_cmp_q av_inv_q strcmp strncmp memcmp av_strcasecmp
    av_strncasecmp AV_RB8 AV_RN16 AV_RN32 AV_RN64 AV_RN16A AV_RN32A AV_RN64A AV_RL16A AV_RL32A AV_RB16A AV_RB32A AV_RB48 AV_RL48 AV_RL64A AV_RB64A av_float2int av_int2float av_int2double av_double2int av_sat_add32 av_sat_sub32 av_sat_dadd32
    av_sat_dsub32 av_mod_uintp2 av_zero_extend MUL64 MULL MULH MAC16 MUL16 FFSIGN mid_pred sign_extend zero_extend NEG_USR32 NEG_SSR32 show_bits1 show_bits_long show_sbits av_pix_fmt_desc_get av_pix_fmt_count_planes av_get_bytes_per_sample
    av_get_bits_per_sample av_image_get_buffer_size av_image_get_linesize ff_sqrt ff_celt isspace isdigit toupper tolower av_toupper av_tolower av_isdigit av_isspace strtol strtoul strtod atoi bytestream2_peek_le16 bytestream2_peek_be16
    bytestream2_peek_le24 bytestream2_peek_be24 bytestream2_peek_ne16 get_sr_golomb ffio_limit av_strstart strchr strrchr strstr av_reverse av_bswap64 avio_size avio_feof av_fifo_can_read av_fifo_can_write __builtin_expect __builtin_bswap16
    __builtin_bswap32 __builtin_bswap64 __builtin_clz __builtin_ctz __builtin_clzll __builtin_popcount __builtin_constant_p ff_ctz ff_clz ff_log2 ff_log2_16bit av_parity ff_ctzll'''.split())


def macroargs(s, i):
    d, q, j = 0, None, i
    while j < len(s):
        c = s[j]
        if q:
            if c == '\\': j += 1
            elif c == q: q = None
        elif c in '"\'': q = c
        elif c == '(': d += 1
        elif c == ')':
            d -= 1
            if d == 0: return s[i + 1:j]
        j += 1
    return ''


def text(tu, n):
    L = n.get('R') or n.get('L')
    if not L: return ''
    return re.sub(r'\s+', ' ', tu.text(L[0])[L[2]:L[3]])[:150]


class Check:
    def __init__(self, mod, tu): self.m, self.tu, self.out = mod, tu, []; self.pure = {}; self.writes = {}

    def add(self, cls, n, fn, extra=''):
        L = n.get('R') or n.get('L') or ('', 0)
        f = self.tu.path if L[0] == self.tu.main else os.path.relpath(L[0], ROOT) if L[0][0] == '/' else L[0]
        self.out.append(f'{cls:9}{f}:{L[1]}: {fn}: {text(self.tu, n)}{extra}')

    def effects(self, n):
        """The side effects of an expression: names of variables that it changes and of functions that it calls."""
        r = set()
        def v(x, p):
            k = x['kind']
            if k == 'UnaryOperator' and x['opcode'] in ('++', '--') or k == 'CompoundAssignOperator' or k == 'BinaryOperator' and x['opcode'] == '=': r.add('=' + text(self.tu, x['inner'][0]))
            elif k == 'CallExpr':
                f = strip(x['inner'][0]); nm = f.get('referencedDecl', {}).get('name', '*')
                if nm not in NOEFFECT and not self.ispure(nm): r.add(nm)
        walk(n, v); return r

    def ispure(self, nm):
        if nm in self.pure: return self.pure[nm]
        self.pure[nm] = False  # recursion
        d = self.tu.top.get(nm); b = body(d) if d and d['kind'] == 'FunctionDecl' else None
        if b is None: return False
        own = {x['id'] for x in params(d)}; ok = [True]
        def coll(x, p):
            if x['kind'] == 'VarDecl' and x.get('storageClass') != 'static': own.add(x['id'])
        walk(b, coll)
        def v(x, p):
            k = x['kind']
            if k == 'UnaryOperator' and x['opcode'] in ('++', '--') or k == 'CompoundAssignOperator' or k == 'BinaryOperator' and x['opcode'] == '=':
                t = noparen(x['inner'][0])
                while t['kind'] in ('MemberExpr', 'ArraySubscriptExpr') and not t.get('isArrow'):
                    t = noparen(t['inner'][0])
                    while t['kind'] == 'ImplicitCastExpr' and t['castKind'] == 'ArrayToPointerDecay': t = noparen(t['inner'][0])
                if not (t['kind'] == 'DeclRefExpr' and t['referencedDecl']['id'] in own): ok[0] = False
            elif k == 'CallExpr':
                f = strip(x['inner'][0]); c = f.get('referencedDecl', {}).get('name', '*')
                if c not in NOEFFECT and not self.ispure(c): ok[0] = False
        walk(b, v); self.pure[nm] = ok[0]; return ok[0]

    def written(self, nm):
        """Fields and global variables that a function (or what it calls) changes."""
        if nm in self.writes: return self.writes[nm]
        r = self.writes[nm] = set(); d = self.tu.top.get(nm); b = body(d) if d and d['kind'] == 'FunctionDecl' else None
        if b is None: return r
        def v(x, p):
            k = x['kind']
            if k == 'UnaryOperator' and x['opcode'] in ('++', '--', '&') or k == 'CompoundAssignOperator' or k == 'BinaryOperator' and x['opcode'] == '=': self.target(x['inner'][0], r)
            elif k == 'CallExpr': r.update(self.written(strip(x['inner'][0]).get('referencedDecl', {}).get('name', '*')))
        walk(b, v); return r

    def target(self, n, r):
        n = strip(n); e = ''
        while n['kind'] == 'ArraySubscriptExpr' or n['kind'] == 'UnaryOperator' and n['opcode'] in ('*', '++', '--'): n = strip(n['inner'][0]); e = '[]'
        if n['kind'] == 'MemberExpr': r.add(f"{n.get('name')}{e}")
        elif n['kind'] == 'DeclRefExpr': r.add(n['referencedDecl']['id'] + e)

    def reads(self, n, lvalue=False):
        r = set()
        if not lvalue and n['kind'] != 'UnaryOperator': self.target(n, r)
        def v(x, p):
            if x['kind'] == 'ArraySubscriptExpr' and (not lvalue or x is not strip(n)): self.target(x, r)
            if x['kind'] == 'MemberExpr': r.add(x.get('name'))
            elif x['kind'] == 'DeclRefExpr': r.add(x['referencedDecl']['id'])
        walk(n, v); return r

    def changes(self, n):
        r = set()
        def v(x, p):
            k = x['kind']
            if k == 'UnaryOperator' and x['opcode'] in ('++', '--') or k == 'CompoundAssignOperator' or k == 'BinaryOperator' and x['opcode'] == '=': self.target(x['inner'][0], r)
            elif k == 'CallExpr':
                r.update(self.written(strip(x['inner'][0]).get('referencedDecl', {}).get('name', '*')))
                for a in x['inner'][1:]:
                    a = strip(a)
                    if a['kind'] == 'UnaryOperator' and a['opcode'] == '&': self.target(a['inner'][0], r)
        walk(n, v); return r

    def width(self, n):
        """Upper bound of the number of bits of a value, None if unknown."""
        n = strip(n); k = n['kind']
        if k == 'IntegerLiteral': return int(n['value']).bit_length()
        if k == 'UnaryOperator' and n['opcode'] == '!' or k == 'BinaryOperator' and n['opcode'] in ('==', '!=', '<', '>', '<=', '>=', '&&', '||'): return 1
        if k == 'BinaryOperator' and n['opcode'] == '&':
            w = [x for x in map(self.width, n['inner']) if x is not None]; return min(w) if w else None
        if k == 'BinaryOperator' and n['opcode'] in ('|', '^'): w = [self.width(x) for x in n['inner']]; return None if None in w else max(w)
        if k == 'ConditionalOperator': w = [self.width(x) for x in n['inner'][1:]]; return None if None in w else max(w)
        if k == 'CallExpr':
            f = strip(n['inner'][0]).get('referencedDecl', {}).get('name', '')
            if f in ('get_bits1', 'get_rac', 'get_cabac', 'vp89_rac_get'): return 1
            if f in ('get_bits', 'show_bits'): a = strip(n['inner'][2]); return int(a['value']) if a['kind'] == 'IntegerLiteral' else None
        if k == 'DeclRefExpr' and n['referencedDecl']['kind'] == 'EnumConstantDecl': v = self.tu.enums.get(n['referencedDecl']['name']); return v.bit_length() if v is not None and v >= 0 else None
        if k == 'MemberExpr':
            f = self.bits(n)
            if f: return f
        return None

    def bits(self, n):
        t = self.tu.T(n['inner'][0]); t = t[1] if t[0] == 'ptr' else t
        return self.fields().get((t[1], n.get('name'))) if t[0] == 'rec' else None

    def fields(self):
        if hasattr(self, 'bf'): return self.bf
        self.bf = {}
        for nm, d in self.tu.top.items():
            if not nm.startswith('struct '): continue
            for c in d.get('inner', []):
                if c['kind'] == 'FieldDecl' and c.get('isBitfield'):
                    v = self.tu.constval(c['inner'][0]) if c.get('inner') else None
                    if v is not None: self.bf[(nm[7:], c.get('name'))] = v
        return self.bf

    def function(self, d):
        fn = d['name']; tu = self.tu; T = tu.T
        ps = {p['id']: p for p in params(d) if T(p)[0] == 'rec' and T(p)[1] not in c2cs.VALUESTRUCTS}
        statics = {}
        def up(x, p): x['up'] = p
        walk(d, up)
        def visit(n, p):
            k = n['kind']
            if k == 'VarDecl' and n.get('storageClass') == 'static' and 'const' not in n['type']['qualType']: statics[n['id']] = n; self.add('static', n, fn)
            if k == 'UnaryExprOrTypeTraitExpr' and n.get('name', 'sizeof') == 'sizeof':
                t = tu.types.parse(n['argType']['qualType']) if 'argType' in n else T(noparen(n['inner'][0]))
                e = flat(t)[0]
                if e[0] in ('rec', 'ptr') and not self.sizeok(n, e): self.add('sizeof', n['up'] if text(tu, n['up']) else n, fn)
            if k == 'OffsetOfExpr': self.add('offsetof', n, fn)
            if k == 'ConditionalOperator':
                c = noparen(n['inner'][0])
                if c['kind'] == 'BinaryOperator' and c['opcode'] in ('<', '>') and (self.effects(c)) and self.effects(n['inner'][1]) | self.effects(n['inner'][2]): self.add('twice', n, fn)
            if k == 'BinaryConditionalOperator' and self.effects(n['inner'][-1]): self.add('elvis', n, fn)
            if k == 'DeclRefExpr' and n['referencedDecl']['id'] in ps:
                x = n; q = n['up']
                while q and q['kind'] in ('MemberExpr', 'ParenExpr', 'ArraySubscriptExpr') or q and q['kind'] == 'ImplicitCastExpr' and q['castKind'] != 'LValueToRValue': x, q = q, q['up']
                if q and (q['kind'] in ('CompoundAssignOperator',) or q['kind'] == 'BinaryOperator' and q['opcode'] == '=' and q['inner'][0] is x or q['kind'] == 'UnaryOperator' and q['opcode'] in ('++', '--', '&') or q['kind'] == 'CallExpr'): self.add('byvalue', q, fn)
            if k == 'CallExpr':
                a = n['inner'][1:]; ef = [self.effects(x) for x in a]
                if sum(bool(e) for e in ef) > 1 or any(self.changes(x) & self.reads(y) for x in a if self.effects(x) for y in a if y is not x and strip(y)['kind'] != 'UnaryOperator' and self.T_scalar(y)): self.add('order', n, fn)
                f = strip(n['inner'][0]).get('referencedDecl', {}).get('name')
                if f == 'memset':
                    t = T(strip(a[0])); e = flat(t[1] if t[0] == 'ptr' else t)[0]
                    if e[0] in ('rec', 'ptr') and self.width(a[1]) != 0: self.add('fill', n, fn)
            if k == 'BinaryOperator' and n['opcode'] not in ('=', ',', '&&', '||'):
                x, y = n['inner']
                if self.effects(x) and self.changes(x) & self.reads(y) or self.effects(y) and self.changes(y) & self.reads(x): self.add('order', n, fn)
            if k == 'BinaryOperator' and n['opcode'] == '=':
                x, y = n['inner']; w = self.changes(y); l = strip(x)
                if w and l['kind'] != 'DeclRefExpr' and w & self.reads(x, True) - {l.get('name')}: self.add('order', n, fn)
                elif self.changes(x) & self.reads(y): self.add('order', n, fn)
            if k == 'CompoundAssignOperator' and self.effects(n['inner'][1]):
                if self.changes(n['inner'][1]) & self.reads(n['inner'][0]): self.add('compound', n, fn)
            if k in ('CompoundAssignOperator', 'BinaryOperator') and (k[0] == 'C' or n['opcode'] == '=') or k == 'UnaryOperator' and n['opcode'] in ('++', '--'):
                l = strip(n['inner'][0])
                if l['kind'] == 'MemberExpr' and (b := self.bits(l)):
                    w = self.width(n['inner'][1]) if k == 'BinaryOperator' or k[0] == 'C' and n['opcode'] in ('|=', '^=') else None
                    if k[0] == 'C' and n['opcode'] in ('&=', '>>='): w = 0
                    if w is None or w > b: self.add('bitfield', n, fn, f'   [{b} bits]')
            if k in ('ImplicitCastExpr', 'CStyleCastExpr'):
                ck = n.get('castKind')
                if ck == 'PointerToIntegral': self.add('address', n, fn)
                if ck == 'FloatingToIntegral':
                    t = T(n)
                    if t[0] == 'int' and (t[1] == 64 or not t[2]): self.add('floatint', n, fn, f'   [{c2cs.csnum(t)}]')
        walk(d, visit)

    def T_scalar(self, n):
        try: return scalar(self.tu.T(n))
        except Exception: return False

    def sizeok(self, n, e):
        """Is the size a factor of the count of an allocation or copy of elements of this type?"""
        p = n['up']
        if p['kind'] == 'BinaryOperator' and p['opcode'] == '/' or p['kind'] in ('ParenExpr', 'ImplicitCastExpr') and p['up']['kind'] == 'BinaryOperator' and p['up']['opcode'] == '/': return True
        c = n
        while p and p['kind'] in ('ParenExpr', 'ImplicitCastExpr', 'CStyleCastExpr') or p and p['kind'] == 'BinaryOperator' and p['opcode'] == '*': c, p = p, p['up']
        if not p or p['kind'] != 'CallExpr': return False
        f = strip(p['inner'][0]).get('referencedDecl', {}).get('name'); T = self.tu.T
        def el(x):
            x = strip(x); t = T(x)
            if t[0] == 'ptr': t = t[1]
            return flat(t)[0]
        if f in ('memset', 'memcpy', 'memmove', 'memcmp'): return el(p['inner'][1]) == e and (f == 'memset' or el(p['inner'][2]) == e)
        if f in ALLOC or f in ('av_refstruct_allocz', 'av_refstruct_pool_alloc', 'av_refstruct_alloc_ext', 'av_refstruct_pool_alloc_ext'):
            q = p['up']
            while q and q['kind'] in ('ParenExpr', 'ImplicitCastExpr', 'CStyleCastExpr', 'ConditionalOperator'): q = q['up']
            if q and q['kind'] == 'VarDecl': t = T(q)
            elif q and q['kind'] == 'BinaryOperator' and q['opcode'] == '=': t = T(q['inner'][0])
            else: return False
            return t[0] == 'ptr' and (flat(t[1])[0] == e or t[1] == ('void',))
        if f in ('av_fast_malloc', 'av_fast_mallocz', 'av_reallocp', 'av_reallocp_array', 'av_fast_padded_malloc'): t = T(strip(p['inner'][1])); return t[0] == 'ptr' and t[1][0] == 'ptr' and flat(t[1][1])[0] == e
        if f in ('qsort', 'bsearch', 'av_dynarray2_add'): return True
        return False


def ignored(mod, path):
    s = open(f'{ROOT}/{path}', encoding='latin1').read()
    for a, b in mod.cfg.get('patch', {}).items(): s = s.replace(a, b)
    s = re.sub(r'/\*.*?\*/', lambda m: re.sub(r'[^\n]', ' ', m.group(0)), s, flags=re.S); s = re.sub(r'//[^\n]*', '', s); r = []
    for m in re.finditer(IGNORED, s):
        a = re.sub(r'"(?:[^"\\]|\\.)*"', '""', macroargs(s, m.end() - 1))
        if re.search(r'\+\+|--|[^=!<>]=[^=]', a) or [x for x in re.findall(r'\b([A-Za-z_]\w*)\s*\(', a) if x not in PURE]: r.append(f'{"ignored":9}{path}:{s.count(chr(10), 0, m.start()) + 1}: {m.group(1)}({re.sub(chr(92) + "s+", " ", a)[:150]})')
    for m in re.finditer(r'^[ \t]*#[ \t]*(?:el)?if.*(?:ARCH_|__GNUC__|__clang__|__SSE|__AVX|__x86|__OPTIMIZE|GCC_VERSION|INLINE_ASM|X86ASM|FAST_UNALIGNED|HAVE_FAST|BIGENDIAN|CONFIG_SMALL|HAVE_SSE|HAVE_MMX|FAST_64BIT|HAVE_SIMD_ALIGN).*$', s, re.M): r.append(f'{"arch":9}{path}:{s.count(chr(10), 0, m.start()) + 1}: {m.group(0).strip()}')
    return r


def run(name):
    cfg = MODULES[name]; out = []
    try:
        m = Module(name, dict(cfg, base=None), {}); m.base = None
        for i, p in enumerate(cfg['src']):
            out += ignored(m, p)
            tu = TU(m, p, f'chk{i}'); c = Check(m, tu); reach = set(); st = [nm for nm, d in tu.top.items() if d['kind'] == 'FunctionDecl' and body(d) and d.get('L') and d['L'][0] == tu.main]
            while st:
                nm = st.pop(); d = tu.top.get(nm)
                if nm in reach or d is None or d['kind'] != 'FunctionDecl' or not body(d) or nm in c2cs.CLIB or nm in cfg.get('skip', ()) or d['L'][0].startswith('/usr'): continue
                reach.add(nm); walk(d, lambda x, p: st.append(x['referencedDecl']['name']) if x['kind'] == 'DeclRefExpr' and x['referencedDecl']['kind'] == 'FunctionDecl' else None)
                c.function(d)
            out += c.out
    except Exception as e:
        if os.environ.get('C2CS_TRACE'): raise
        out.append(f'FAIL {name} {type(e).__name__} {e}')
    return out


def main():
    a = sys.argv[1:]; only = None
    if a[:1] == ['-c']: only = set(a[1].split(',')); a = a[2:]
    seen = set()
    with multiprocessing.Pool(int(os.environ.get('C2CS_JOBS', 3)), maxtasksperchild=1) as pool:
        for r in pool.imap(run, a or list(MODULES), 1):
            for x in r:
                if x in seen or only and x.split()[0] not in only and not x.startswith('FAIL'): continue
                seen.add(x); print(x, flush=True)


if __name__ == '__main__': main()
