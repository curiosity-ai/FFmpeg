#!/usr/bin/env python3
"""Translates C files of this tree to safe C#, from clang's typed AST.

usage: c2cs.py [module ...]      modules are listed in modules.py; no argument = all

Every module (a few .c files) becomes one partial class derived from CLib (or from another module). Pointers become small structs
(PU8, PS16 ... = byte[] + offset; SPtr<T> = T[] + offset), C structs become classes, `int *out` parameters become `ref`, local arrays
become fields of the module instance (so nothing is allocated per call). Helpers named in the hand-written CLib win over C definitions;
other inline functions and tables of headers are translated where a module uses them. A function listed in a module's `skip` is left
to a hand-written partial class."""
import gc, json, multiprocessing, os, pickle, re, subprocess, sys, types
sys.setrecursionlimit(20000)
HERE = os.path.dirname(os.path.abspath(__file__)); sys.path.insert(0, HERE)
from ctypes_ import *
from modules import MODULES
DN = os.path.abspath(HERE + '/../..'); ROOT = os.path.abspath(DN + '/..'); REF = os.path.realpath(DN + '/artifacts/reference')

P = dict(PRI=100, UN=90, MUL=80, ADD=70, SHL=60, REL=50, EQ=45, AND=40, XOR=38, OR=36, LAND=30, LOR=28, COND=20, ASG=10)
OPP = {'*': 80, '/': 80, '%': 80, '+': 70, '-': 70, '<<': 60, '>>': 60, '<': 50, '>': 50, '<=': 50, '>=': 50, '==': 45, '!=': 45, '&': 40, '^': 38, '|': 36, '&&': 30, '||': 28}
KEYWORDS = set('abstract as base bool byte catch char checked class const decimal delegate event explicit extern false finally fixed foreach implicit in interface internal is lock long namespace new null object operator out override params private protected public readonly ref sbyte sealed short stackalloc static string struct this throw true try typeof uint ulong unchecked unsafe ushort using virtual void field'.split())
ALLOC = {'av_malloc', 'av_mallocz', 'av_calloc', 'av_malloc_array', 'av_realloc', 'av_realloc_array', 'av_realloc_f', 'av_memdup', 'av_fast_realloc', 'av_reallocp_array'}
REFVOID = {'av_freep', 'av_fast_malloc', 'av_fast_mallocz', 'av_fast_padded_malloc', 'av_fast_padded_mallocz', 'av_reallocp', 'av_reallocp_array'}
LOG = ['-DC2CS_LOG'] if os.environ.get('C2CS_LOG') else []
VALUESTRUCTS = {'AVRational', 'VLCElem', 'SoftFloat', 'SoftFloat_IEEE754', 'BitCount', 'MLZDict'}
LEBITS = {'get_bits', 'get_bits1', 'show_bits', 'skip_bits', 'skip_bits1', 'get_sbits', 'get_bits_long', 'get_bitsz', 'get_vlc2', 'get_bits64', 'show_bits_long', 'get_unary', 'show_bits1', 'get_sbits_long', 'get_xbits', 'decode012', 'decode210'}
OBJFIELDS = {'priv_data', 'opaque', 'logctx', 'log_ctx', 'hwaccel_picture_private'}
OBJFIELDS0 = set(OBJFIELDS)


def near(mod): # patched headers are not next to the headers that they include
    return sorted({f'-idirafter{ROOT}/{os.path.dirname(f)}' for f in mod.cfg.get('incpatch', {})})

class Ex:
    """An expression: code, precedence, C type; b: C# bool; rep: representation of a struct pointer (obj/sptr/object);
    const: known value; var: assignable variable; pb/po: base and offset of pointer sums; nul: null pointer."""
    __slots__ = ('c', 'p', 't', 'b', 'rep', 'const', 'var', 'pb', 'po', 'nul', 'sym', 's', 'lit', 'decay')
    def __init__(self, c, p, t, **k):
        self.c, self.p, self.t = c, p, t
        self.b = self.decay = self.var = self.nul = self.sym = self.lit = False; self.rep = self.const = self.pb = self.po = self.s = None
        for a, v in k.items(): setattr(self, a, v)
    def par(self, prec): return self.c if self.p >= prec else '(' + self.c + ')'


class LV:
    """An lvalue. kind: var(code) idx(base Ex, index code) inc/dec(pointer variable code: *p++ / *p--)."""
    def __init__(self, kind, t, code=None, base=None, idx=None, rep=None): self.kind, self.t, self.code, self.base, self.idx, self.rep = kind, t, code, base, idx, rep


def scalar(t): return t[0] in ('int', 'flt')
def csnum(t):
    if t[0] == 'flt': return 'float' if t[1] == 32 else 'double'
    return {8: ('byte', 'sbyte'), 16: ('ushort', 'short'), 32: ('uint', 'int'), 64: ('ulong', 'long')}[t[1]][t[2]]
def pnum(t): return ('PF' if t[0] == 'flt' else 'PS' if t[2] else 'PU') + str(t[1])
def wrap(v, t):
    if t[0] != 'int': return v
    v &= (1 << t[1]) - 1
    return v - (1 << t[1]) if t[2] and v >> (t[1] - 1) else v
def fits(v, t): return wrap(v, t) == v
def lit(v, t):
    if t[0] == 'flt':
        if isinstance(v, int): return (str(v) + ('f' if t[1] == 32 else 'd'))
        return v
    if t[1] == 64: return ('long.MinValue' if v == -2**63 else f'{v}L') if t[2] else f'{v}UL'
    if t[1] == 32: return ('int.MinValue' if v == -2**31 else str(v)) if t[2] else f'{v}u'
    return str(v)
def cid(n): return '@' + n if n in KEYWORDS else n


class Module:
    def __init__(self, name, cfg, done):
        self.name, self.cfg = name, cfg
        self.base = done.get(cfg.get('base', 'Dsp'))
        self.known = set(CLIB) | (self.base.known if self.base else set())
        # names that only some classes see
        chain = [name]; c = cfg
        while (b := c.get('base', 'Dsp' if chain[-1] != 'Dsp' else None)): chain.append(b); c = MODULES[b]
        chain.append(c.get('root', 'CLib'))
        for n, (k, inherited) in OWNED.items():
            if not (k in chain if inherited else name == k): self.known.discard(n)
        self.reps = dict(self.base.reps) if self.base else {}      # key -> 'sptr' | 'box' | 'ref'
        self.funcs = dict(self.base.funcs) if self.base else {}    # key -> (params types, ret)
        self.fields = dict(self.base.fields) if self.base else {}  # record -> [(name, type)]
        self.unions = set(self.base.unions) if self.base else set()
        self.emitted = set(self.known)
        self.delegates = {}
        self.inits = []; self.records = []; self.out = {}; self.extconst = set()
        self.constbody = dict(getattr(base, 'constbody', {})) if (base := locals().get('base') or getattr(self, 'base', None)) else {}
        self.unresolved = set(); self.warn = []; self.patched = set(); self.late = []; self.spans = set(); self.pnames = set(); self.overloads = set()


class TU:
    """One parsed C file."""
    def __init__(self, mod, path, idx):
        self.mod, self.path, self.idx = mod, path, idx
        src = open(f'{ROOT}/{path}', encoding='latin1').read()
        for a, b in mod.cfg.get('patch', {}).items():
            if a in src: src = src.replace(a, b); mod.patched.add(a)
        inc = f'{TMP}/{mod.name}.d'; os.makedirs(inc, exist_ok=True)
        for f, ch in mod.cfg.get('incpatch', {}).items():
            t = open(f'{ROOT}/{f}' if os.path.exists(f'{ROOT}/{f}') else f'{REF}/{f}', encoding='latin1').read()
            for a, b in ch.items():
                if a not in t: raise ValueError(f'{f}: nothing to patch: {a}')
                t = t.replace(a, b)
            for o in {os.path.basename(f), f.split('/', 1)[-1], f}: # found by a plain name, relative to the library and in full
                os.makedirs(os.path.dirname(f'{inc}/{o}'), exist_ok=True)
                open(f'{inc}/{o}', 'w', encoding='latin1').write(t)
        src = self.consts(src)
        self.src = {path: src}
        tmp = f'{TMP}/{mod.name}_{idx}.c'
        open(tmp, 'w', encoding='latin1').write(src)
        self.main = tmp
        cmd = ['clang', '-fsyntax-only', '-Xclang', '-ast-dump=json', '-w', '-D_GNU_SOURCE', '-DHAVE_AV_CONFIG_H', *LOG, f'-I{TMP}/{mod.name}.d', '-I' + ROOT, '-I' + REF, f'-I{ROOT}/{os.path.dirname(path)}',
               '-I' + HERE, *near(mod), *(['-DC2CS_FORMAT'] if path.startswith('libavformat') else []), *mod.cfg.get('defs', []), '-include', 'prelude.h', tmp]
        r = subprocess.run(cmd, capture_output=True, text=True, cwd=ROOT)
        if r.returncode: print(r.stderr[:3000], file=sys.stderr); raise ValueError(f'clang failed on {path}')
        self.ast = json.loads(r.stdout)
        self.le = '#define BITSTREAM_READER_LE' in src
        self.types = Types(); self.decl = {}; self.top = {}; self.cfile = None; self.cline = 0
        self.locate(self.ast)
        self.collect()

    def consts(self, src):
        """`#define NAME 123` -> an enum constant, so that the name survives."""
        done = set()
        ifs = ' '.join(re.findall(r'^[ \t]*#[ \t]*(?:el)?if.*$', src, re.M))
        clean = re.sub(r"'.'|\"(?:[^\"\\\n]|\\.)*\"", lambda m: 'x' * len(m.group(0)), src)
        def f(m):
            n, body = m.group(1), re.sub(r'/\*.*?\*/|//.*', '', m.group(2)).strip()
            if not body or len(re.findall(rf'#[ \t]*define[ \t]+{n}\b', src)) > 1 or re.search(rf'#[ \t]*undef[ \t]+{n}\b', src) or re.search(rf'\b{n}\b', ifs): return m.group(0)
            if clean[:m.start()].count('{') != clean[:m.start()].count('}'): return m.group(0)
            if re.search(r'#[ \t]*include', src[m.end():]): return m.group(0)
            if re.search(rf'##[ \t]*{n}\b|\b{n}[ \t]*##', src): return m.group(0)
            ids = re.findall(r'[A-Za-z_]\w*', re.sub(r'\b0[xX][0-9a-fA-F]+|\b\d+', '0', body))
            if not all(i in done for i in ids) or not re.search(r'\d|\w', body) or '.' in body or '"' in body or "'" in body or '{' in body: return m.group(0)
            try: v = eval(re.sub(r'(\d)[uUlL]+\b', r'\1', re.sub(r'\b0+(\d)', r'0o\1', body)) if not ids else '0')
            except Exception: return m.group(0)
            if not isinstance(v, int) or not -2**31 <= v < 2**31 or re.search(r'\d[uUlL]', body): return m.group(0)
            if self.mod.constbody.setdefault(n, (body, self.path))[0] != body: return m.group(0) # another file of the class has another value
            done.add(n)
            return f'enum {{ {n} = {body} }};'
        return re.sub(r'^#[ \t]*define[ \t]+(\w+)[ \t]+((?:[^\n\\])+)$', f, src, flags=re.M)

    def text(self, file):
        if file == self.main: file = self.path
        if file not in self.src:
            try: self.src[file] = open(file if file[0] == '/' else f'{ROOT}/{file}', encoding='latin1').read()
            except OSError: self.src[file] = ''
        return self.src[file]

    def locate(self, n):
        """Resolves clang's differential locations: adds n['L'] = (file, line, offset, end offset, macro?)."""
        def one(l):
            if 'file' in l: self.cfile = l['file']
            if 'line' in l: self.cline = l['line']
        def loc(l):
            if 'spellingLoc' in l or 'expansionLoc' in l:
                one(l.get('spellingLoc', {})); e = l.get('expansionLoc', {}); one(e)
                return (self.cfile, self.cline, e.get('offset', 0), e.get('tokLen', 1), True)
            one(l)
            return (self.cfile, self.cline, l.get('offset', 0), l.get('tokLen', 1), False) if l else None
        stack = [n]
        def rec(n):
            here = None
            for k, v in n.items():
                if k == 'loc' and isinstance(v, dict):
                    here = loc(v)
                elif k == 'range':
                    b = loc(v.get('begin', {})); e = loc(v.get('end', {}))
                    if b: n_L = (b[0], b[1], b[2], (e[2] + e[3]) if e else b[2] + b[3], b[4]); self_L[id(n)] = n_L
                elif k in ('inner', 'array_filler'):
                    for c in v:
                        if isinstance(c, dict): rec(c)
                    if k == 'inner': n[k] = [c for c in v if not c.get('kind', '').endswith(('Attr', 'Comment'))]
            n['L'] = here or self_L.get(id(n))
            if id(n) in self_L: n['R'] = self_L[id(n)]
        self_L = {}
        rec(n)

    def collect(self):
        T = self.types
        def anon(n, parent):
            inner = n.get('inner', [])
            for j, c in enumerate(inner):
                if c['kind'] == 'RecordDecl':
                    if not c.get('name'):
                        c['anon'] = True; i = f"{c['L'][1]}:{c['loc'].get('col', c['loc'].get('expansionLoc', {}).get('col'))}"
                        f = inner[j + 1].get('name') if j + 1 < len(inner) and inner[j + 1]['kind'] == 'FieldDecl' else None
                        c['name'] = f"{parent}_{f}" if f else f"{parent}_s{c['L'][1]}"; T.anon[i] = c['name']
                    anon(c, c['name'])
                elif c['kind'] == 'FunctionDecl':
                    pass
        named = {}
        for n in self.ast['inner']:
            if n['kind'] == 'TypedefDecl':
                own = self.find_owned(n)
                if own: named[own] = n['name']
        for n in self.ast['inner']:
            if n['kind'] == 'RecordDecl' and not n.get('name'):
                nm = named.get(n['id']) or f"Anon{n['L'][1]}"
                n['name'] = nm; T.anon[f"{n['L'][1]}:{n['loc'].get('col')}"] = nm
        anon(self.ast, 'S')
        for n in self.ast['inner']:
            k, name = n['kind'], n.get('name')
            if k == 'TypedefDecl':
                own = self.find_owned(n)
                rec = next((x for x in self.ast['inner'] if x['id'] == own), None) if own else None
                if rec is not None and rec['kind'] == 'RecordDecl': T.typedefs[name] = ('rec', rec['name'])
                elif rec is not None: T.typedefs[name] = INT
                else: T.typedefs.setdefault(name, n['type'].get('desugaredQualType') or n['type']['qualType'])
            elif k == 'RecordDecl' and n.get('completeDefinition'): self.addrec(n)
            elif k == 'FunctionDecl':
                if any(c['kind'] == 'CompoundStmt' for c in n.get('inner', [])) or name not in self.top: self.top[name] = n
            elif k == 'VarDecl':
                if 'init' in n or name not in self.top or 'init' not in self.top[name] and n.get('storageClass') != 'extern': self.top[name] = n
            elif k == 'EnumDecl':
                for c in n.get('inner', []):
                    if c['kind'] == 'EnumConstantDecl': self.decl[c['id']] = c; c['enum'] = n
        self.enumvals()

    def enumvals(self):
        """Values of the enum constants of the main file."""
        self.enums = {}; self.local = {}
        def loc(n, p):
            if n['kind'] != 'EnumDecl': return
            v = -1
            for c in n.get('inner', []):
                if c['kind'] != 'EnumConstantDecl': continue
                val = self.constval(c['inner'][0]) if c.get('inner') else None
                v = val if val is not None else v + 1
                self.local[c['name']] = v
        for n in self.ast['inner']:
            if n['kind'] == 'FunctionDecl' and n['L'] and n['L'][0] == self.main: walk(n, loc)
        for n in self.ast['inner']:
            if n['kind'] != 'EnumDecl': continue
            v = -1
            for c in n.get('inner', []):
                if c['kind'] != 'EnumConstantDecl': continue
                i = next((x for x in c.get('inner', []) if x['kind'] not in ('FullComment',)), None)
                val = self.constval(i) if i else None
                v = val if val is not None else v + 1
                self.enums[c['name']] = v

    def constval(self, n):
        if n['kind'] == 'ConstantExpr' and 'value' in n: return int(n['value'])
        for c in n.get('inner', []):
            r = self.constval(c)
            if r is not None and n['kind'] in ('ConstantExpr', 'ImplicitCastExpr', 'ParenExpr'): return r
        return None

    def find_owned(self, n):
        for c in n.get('inner', []):
            if 'ownedTagDecl' in c: return c['ownedTagDecl']['id']
        return None

    def addrec(self, n):
        for c in n.get('inner', []):
            if c['kind'] == 'RecordDecl' and c.get('completeDefinition'): self.addrec(c)
        if 'name' in n: self.top.setdefault('struct ' + n['name'], n)

    def fieldlist(self, name):
        """(name, type, bits) of a record; members of anonymous records are merged in."""
        n = self.top.get('struct ' + name)
        if n is None: return []
        r = []
        for c in n.get('inner', []):
            if c['kind'] != 'FieldDecl': continue
            t = self.T(c)
            if not c.get('name'): r += self.fieldlist(t[1]) if t[0] == 'rec' else []
            else: r.append((c['name'], t))
        return r

    def bitfields(self, name):
        """Widths of the bit fields of a record"""
        n = self.top.get('struct ' + name) or {}; r = {}
        for c in n.get('inner', []):
            if c['kind'] != 'FieldDecl' or not c.get('isBitfield'): continue
            x = c['inner'][0]
            while x['kind'] != 'ConstantExpr' and x['kind'] != 'IntegerLiteral' and x.get('inner'): x = x['inner'][0]
            r[c.get('name')] = int(x['value'])
        return r

    def T(self, n):
        ty = n['type'] if 'type' in n else n['argType']
        try: return self.types.parse(ty['qualType'])
        except Exception:
            return self.types.parse(ty['desugaredQualType'])


def strip(n):
    while n['kind'] in ('ParenExpr', 'ImplicitCastExpr', 'CStyleCastExpr', 'ConstantExpr', 'FullExpr') and n.get('inner'): n = n['inner'][-1] if n['kind'] != 'CStyleCastExpr' else n['inner'][0]
    return n
def noparen(n):
    while n['kind'] in ('ParenExpr', 'ConstantExpr'): n = n['inner'][0]
    return n
def walk(n, f, parent=None):
    if not n or 'kind' not in n: return
    f(n, parent)
    for c in n.get('inner', []): walk(c, f, n)
    for c in n.get('array_filler', []): walk(c, f, n)
def body(n): return next((c for c in n.get('inner', []) if c['kind'] == 'CompoundStmt'), None)
def params(n): return [c for c in n.get('inner', []) if c['kind'] == 'ParmVarDecl']


class Tr:
    """Translates the needed declarations of one TU."""
    def __init__(self, mod, tu): self.m, self.tu = mod, tu; self.need = []; self.fn = None; self.stat = {}

    # ---- names and keys -------------------------------------------------------------------------------------------------
    def fkey(self, name):
        """Static functions/variables that exist in several files of the module get a suffix."""
        return self.m.rename.get((self.tu.idx, name), name)

    def key(self, n):
        """Representation key of the variable, field or function an lvalue/call refers to."""
        n = strip(n)
        if n['kind'] == 'DeclRefExpr':
            d = n['referencedDecl']
            if d['kind'] == 'FunctionDecl': return ('ret', self.fkey(d['name']))
            if d['id'] in self.tu.pkey: return self.tu.pkey[d['id']]
            return ('v', self.tu.idx, d['id'])
        if n['kind'] == 'MemberExpr':
            t = self.T(n['inner'][0]); t = t[1] if t[0] == 'ptr' else t
            return ('f', self.owner(t[1], n['name']), n['name'])
        if n['kind'] == 'CallExpr':
            f = strip(n['inner'][0])
            if f['kind'] == 'DeclRefExpr' and f['referencedDecl']['kind'] == 'FunctionDecl': return ('ret', self.fkey(f['referencedDecl']['name']))
        if n['kind'] == 'BinaryOperator' and n['opcode'] == '=': return self.key(n['inner'][0])
        return None

    def owner(self, rec, field): return rec
    def T(self, n): return self.tu.T(n)

    # ---- analysis ---------------------------------------------------------------------------------------------------------
    def isrecptr(self, t): return t[0] == 'ptr' and t[1][0] == 'rec' and t[1][1] not in VALUESTRUCTS

    def roots(self, n):
        n = strip(n)
        if n['kind'] == 'ConditionalOperator': return self.roots(n['inner'][1]) + self.roots(n['inner'][2])
        if n['kind'] == 'BinaryOperator' and n['opcode'] == ',': return self.roots(n['inner'][1])
        if n['kind'] == 'BinaryOperator' and n['opcode'] in '+-':
            return self.roots(n['inner'][0])
        if n['kind'] == 'UnaryOperator' and n['opcode'] in ('++', '--'): return self.roots(n['inner'][0])
        k = self.key(n)
        return [k] if k else []

    def analyse(self, fn):
        m = self.m
        def mark(n):
            for k in self.roots(n): m.reps[k] = 'sptr'
        def flow(tk, src):
            for k in self.roots(src): m.flows.append((tk, k))
        fname = self.fkey(fn['name']) if fn['kind'] == 'FunctionDecl' else None
        def visit(n, parent):
            k = n['kind']
            if k == 'ArraySubscriptExpr':
                b = n['inner'][0]
                if self.isrecptr(self.T(b)) and strip(b).get('type') and self.T(strip(b))[0] != 'arr':
                    if not (n['inner'][1]['kind'] == 'IntegerLiteral' and False): mark(b)
            elif k == 'BinaryOperator' and n['opcode'] in ('+', '-') and self.T(n)[0] == 'ptr' or k == 'BinaryOperator' and n['opcode'] in ('-', '<', '>', '<=', '>='):
                for c in n['inner']:
                    if self.isrecptr(self.T(c)) and self.T(strip(c))[0] != 'arr': mark(c)
            elif k == 'CompoundAssignOperator' or k == 'UnaryOperator' and n['opcode'] in ('++', '--'):
                if self.isrecptr(self.T(n['inner'][0])): mark(n['inner'][0])
            if k == 'BinaryOperator' and n['opcode'] == '=' and self.isrecptr(self.T(n)):
                tk = self.key(n['inner'][0])
                if tk: flow(tk, n['inner'][1])
            elif k == 'VarDecl' and n.get('inner') and self.isrecptr(self.T(n)) and 'init' in n:
                flow(('v', self.tu.idx, n['id']), n['inner'][-1])
            elif k == 'ReturnStmt' and n.get('inner') and fname and self.isrecptr(self.T(n['inner'][0])):
                flow(('ret', fname), n['inner'][0])
            elif k == 'CallExpr':
                f = strip(n['inner'][0]); args = n['inner'][1:]
                if f['kind'] == 'DeclRefExpr' and f['referencedDecl']['kind'] == 'FunctionDecl':
                    cal = self.fkey(f['referencedDecl']['name'])
                    for i, a in enumerate(args):
                        if self.isrecptr(self.T(a)): flow(('p', cal, i), a)
                        self.refarg(cal, i, a)
                else:
                    sig = self.sig(self.T(n['inner'][0]))
                    for i, a in enumerate(args):
                        if self.isrecptr(self.T(a)): flow(('sig', sig, i), a)
                        a = strip(a)
                        if a['kind'] == 'UnaryOperator' and a['opcode'] == '&': self.box(a)
            elif k == 'DeclRefExpr' and n['referencedDecl']['kind'] == 'FunctionDecl':
                p = parent
                if not (p and p['kind'] == 'ImplicitCastExpr' and p.get('iscallee')):
                    cal = self.fkey(n['referencedDecl']['name'])
                    m.taken.setdefault(cal, set()).add(self.sig(self.T(n)))
            if k == 'CallExpr':
                c = n['inner'][0]
                while c['kind'] in ('ImplicitCastExpr', 'ParenExpr'): c['iscallee'] = True; c = c['inner'][0]
            if k == 'UnaryOperator' and n['opcode'] == '&' and not n.get('asref'): self.box(n)
            if k in ('ImplicitCastExpr', 'CStyleCastExpr') and n.get('castKind') == 'BitCast' and self.isrecptr(self.T(n)):
                x = strip(n)
                if x['kind'] == 'DeclRefExpr' and x['referencedDecl']['id'] in self.tu.pkey and self.T(x) == ('ptr', VOID): m.reps[self.tu.pkey[x['referencedDecl']['id']]] = 'object'
            if k == 'DeclRefExpr' and n['referencedDecl']['id'] in self.tu.pkey:
                self.paramuse(n, parent)
        # parents must be known for parameter uses
        def link(n, p):
            n['up'] = p
        walk(fn, link)
        walk(fn, visit)

    def paramuse(self, n, parent):
        key = self.tu.pkey[n['referencedDecl']['id']]; m = self.m
        if key not in m.cand: return
        p = n['up']; c = n
        while p and p['kind'] in ('ImplicitCastExpr', 'ParenExpr') and p.get('castKind', 'NoOp') in ('LValueToRValue', 'NoOp', 'BitCast'): c, p = p, p['up']
        if p['kind'] == 'UnaryOperator' and p['opcode'] == '*': return
        if p['kind'] == 'ArraySubscriptExpr' and p['inner'][0] is c and p['inner'][1].get('value') == '0' and p['inner'][1]['kind'] == 'IntegerLiteral': return
        if p['kind'] == 'CallExpr' and p['inner'][0] is not c:
            f = strip(p['inner'][0]); i = next(i for i, a in enumerate(p['inner'][1:]) if a is c)
            if f['kind'] == 'DeclRefExpr' and f['referencedDecl']['kind'] == 'FunctionDecl':
                cal = self.fkey(f['referencedDecl']['name'])
                if ('p', cal, i) in m.allparams: m.refdep.append((key, ('p', cal, i))); return
                if self.extref(cal, self.T(c), c, i): return
        m.cand.discard(key)

    def extref(self, cal, t, a, i=None):
        """Does the hand-written function take this pointer argument by reference?"""
        sg = CLIBSIG.get('LE_' + cal if self.tu.le and cal in LEBITS else cal)
        if sg is not None and i is not None and i < len(sg): return any(x.startswith('ref ') for x in sg[i])
        if cal in REFVOID: return True
        if cal in ('memcpy', 'memset', 'memmove', 'memcmp') or cal.startswith('AV_') or cal in VALPTR: return False
        return t[0] == 'ptr' and (t[1][0] in ('int', 'flt', 'ptr') or t[1][0] == 'rec' and t[1][1] in VALUESTRUCTS)

    def addressable(self, a):
        """& operand that C# can pass by reference: a variable, a field, or an element of U8/pointer arrays."""
        x = noparen(a)
        if x['kind'] == 'DeclRefExpr': return x['referencedDecl']['kind'] in ('VarDecl', 'ParmVarDecl')
        if x['kind'] == 'MemberExpr': return True
        if x['kind'] == 'ArraySubscriptExpr': t = self.T(x); return t[0] == 'ptr' or t[:2] == ('int', 8) and not t[2] or t[0] == 'rec'
        return False

    def refarg(self, cal, i, a):
        m = self.m; key = ('p', cal, i); t = self.T(a)
        if t[0] != 'ptr' or self.isrecptr(t): return
        s = strip(a)
        amp = s['kind'] == 'UnaryOperator' and s['opcode'] == '&' and self.T(s['inner'][0])[0] in ('int', 'flt', 'ptr', 'rec') and self.addressable(s['inner'][0])
        if amp and self.isrecptr(self.T(s)): return
        if m.base and m.base.reps.get(key) == 'ref':
            if amp: s['asref'] = True
            elif s['kind'] == 'DeclRefExpr' and s['referencedDecl']['id'] in self.tu.pkey: m.refdep.append((self.tu.pkey[s['referencedDecl']['id']], key))
            return
        if key in m.allparams:
            if key not in m.cand and key not in m.candseen: return
            if amp: s['asref_if'] = key; m.boxif.append((key, self.boxkey(s['inner'][0]))); s['asref'] = True; return
            if s['kind'] == 'DeclRefExpr' and s['referencedDecl']['id'] in self.tu.pkey: m.refdep.append((key, self.tu.pkey[s['referencedDecl']['id']])); m.refdep2.append((key, self.tu.pkey[s['referencedDecl']['id']])); return
            m.cand.discard(key)
        elif amp and self.extref(cal, self.T(s), s, i): s['asref'] = True

    def boxkey(self, x):
        x = noparen(x)
        return self.key(x) if x['kind'] in ('DeclRefExpr', 'MemberExpr') else None

    def box(self, n):
        x = noparen(n['inner'][0]); t = self.T(x)
        if t[0] in ('int', 'flt', 'ptr') or t[0] == 'rec' and t[1] in VALUESTRUCTS:
            k = self.boxkey(x)
            if k: self.m.boxes.add(k)

    def sig(self, t):
        if t[0] == 'ptr': t = t[1]
        return repr(t)

    # ---- C# types ------------------------------------------------------------------------------------------------------------
    def cs(self, t, rep=None):
        k = t[0]
        if scalar(t): return csnum(t)
        if k == 'void': return 'void'
        if k == 'cstr': return 'string'
        if k == 'cfac': return 'Func<object>'
        if k == 'rec': self.want('struct ' + t[1]); return t[1]
        if k == 'arr': return self.cs(('ptr', t[1]), 'sptr')
        if k == 'fn': return self.delegate(t)
        e, _ = flat(t[1])
        if e[0] == 'void': return 'object' if rep == 'object' else 'PU8'
        if scalar(e): return pnum(e)
        if e[0] == 'fn': return self.delegate(e)
        if e[0] == 'rec':
            if rep == 'sptr' or e[1] in VALUESTRUCTS or t[1][0] == 'arr': return f'SPtr<{self.cs(e)}>'
            return self.cs(e)
        return f'SPtr<{self.cs(e, "obj")}>'

    def delegate(self, t):
        sig = repr(t)
        if "'AVTXContext'" in sig: return 'av_tx_fn'
        if self.m.base and sig in self.m.base.delegates: return self.m.base.delegates[sig]
        if sig not in self.m.delegates:
            self.m.delegates[sig] = None
            ps = ', '.join(f'{self.cs(a, self.m.reps.get(("sig", sig, i)))} a{i}' for i, a in enumerate(t[2]))
            name = f'Fn{len(self.m.delegates) + self.m.dbase}'
            self.m.delegates[sig] = name
            self.m.delcode.append(f'public delegate {self.cs(t[1], "obj")} {name}({ps});')
        return self.m.delegates[sig]

    def want(self, name):
        """Queues a declaration for translation unless CLib or the module already has it."""
        k = name.replace('struct ', '')
        if k in self.m.emitted: return
        self.m.emitted.add(k)
        self.need.append(name)

    def default(self, t, rep=None):
        if scalar(t): return '0'
        if t[0] == 'ptr' and (self.isrecptr(t) and rep != 'sptr' or t[1][0] == 'fn' or rep == 'object'): return 'null'
        return 'default'

    # ---- expressions -------------------------------------------------------------------------------------------------------------
    def I(self, e):
        """Integer value of an expression that may be a C# bool."""
        return Ex(f'({e.c} ? 1 : 0)', 100, INT) if e.b else e

    def cond(self, n):
        e = self.E(n)
        if e.b: return e
        return self.nonzero(e)

    def nonzero(self, e):
        if e.nul: return Ex('false', 100, INT, b=True)
        if e.t[0] in ('ptr', 'arr', 'fn'):
            if e.s is not None: return Ex('true', 100, INT, b=True)
            if e.rep in ('obj', 'object') or e.t[0] == 'fn' or e.t[0] == 'ptr' and e.t[1][0] == 'fn': return Ex(f'{e.par(45)} != null', 45, INT, b=True)
            return Ex(f'!{e.par(100)}.IsNull', 90, INT, b=True)
        if e.const is not None and e.lit: return Ex('true' if e.const else 'false', 100, INT, b=True)
        return Ex(f'{e.par(46)} != 0', 45, INT, b=True)

    def idxc(self, e):
        e = self.I(e)
        if e.const is not None and e.lit: return str(wrap(e.const, LONG))
        if e.t[1] == 64 or e.t == UINT: return f'(int){e.par(90)}'
        return e

    def istr(self, i, prec=0): return i if isinstance(i, str) else i.par(prec)

    def scale(self, i, n):
        if n == 1: return i
        if isinstance(i, str) and re.fullmatch(r'-?\d+', i): return str(int(i) * n)
        return Ex(f'{self.istr(i, 80)} * {n}', 80, INT)

    def addidx(self, a, b, op='+'):
        if a in (None, '0'): return b if op == '+' else ('-' + b if isinstance(b, str) else Ex(f'-{b.par(90)}', 90, INT))
        if b == '0': return a
        if isinstance(b, str) and b[0] == '-': op, b = ('-' if op == '+' else '+'), b[1:]
        return Ex(f'{self.istr(a, 70)} {op} {self.istr(b, 71)}', 70, INT)

    def padd(self, p, i, op, t):
        """Pointer sum."""
        n = flat(t[1])[1] if t[1][0] == 'arr' else 1
        i = self.scale(i, n)
        base, off = (p.pb, p.po) if p.pb is not None else (p, None)
        o = self.addidx(off, i, op)
        rep = 'sptr' if p.rep == 'obj' else p.rep
        if o == '0': return Ex(base.c, base.p, t, rep=rep, pb=base, po='0', var=base.var)
        if isinstance(o, str) and o[0] == '-': c = f'{base.par(70)} - {o[1:]}'
        elif isinstance(o, Ex) and o.p == 90 and o.c.startswith('-'): c = f'{base.par(70)} - {o.c[1:]}'
        else: c = f'{base.par(70)} + {self.istr(o, 71)}'
        return Ex(c, 70, t, rep=rep, pb=base, po=o)

    def deref(self, p, t):
        """The lvalue *p."""
        if p.t[0] == 'ptr' and p.rep == 'obj' and p.pb is None: return LV('var', t, p.par(100), rep='objval')
        if t[0] == 'fn': return LV('var', t, p.par(100))
        if p.pb is not None: return LV('idx', t, base=p.pb, idx=p.po)
        return LV('idx', t, base=p, idx='0')

    def L(self, n):
        """Lvalue of an expression."""
        k = n['kind']; t = self.T(n)
        if k in ('ParenExpr', 'ConstantExpr'): return self.L(n['inner'][0])
        if k == 'DeclRefExpr':
            d = n['referencedDecl']; name = self.varname(d); key = self.key(n); r = self.m.reps.get(key)
            if r == 'box': return LV('idx', t, base=Ex(name, 100, ('ptr', t), var=True), idx='0')
            return LV('var', t, name, rep=r)
        if k == 'MemberExpr':
            b = n['inner'][0]; name = n.get('name')
            if not name:  # anonymous record member
                l = self.memberbase(n); return LV('var', t, l, rep='objval')
            if name in OBJFIELDS and t == ('ptr', VOID): return LV('var', t, f'{self.memberbase(n)}.{cid(name)}', rep='object')
            r = self.m.reps.get(self.key(n))
            c = f'{self.memberbase(n)}.{cid(name)}'
            if r == 'box': return LV('idx', t, base=Ex(c, 100, ('ptr', t), var=True), idx='0')
            return LV('var', t, c, rep=r)
        if k == 'ArraySubscriptExpr':
            p = self.E(n['inner'][0]); i = self.E(n['inner'][1])
            if p.t[0] != 'ptr': p, i = i, p
            if p.s is not None: p = Ex(self.strp(p), 100, p.t)
            q = self.padd(p, self.idxc(i), '+', p.t)
            return LV('idx', t, base=q.pb, idx=q.po)
        if k == 'UnaryOperator' and n['opcode'] == '*':
            s = noparen(n['inner'][0])
            u = s
            while u['kind'] in ('ImplicitCastExpr', 'ParenExpr') and u.get('castKind', 'NoOp') in ('NoOp',): u = u['inner'][0]
            if u['kind'] == 'UnaryOperator' and u['opcode'] in ('++', '--') and u.get('isPostfix') and t[0] != 'arr' and not self.isobj(u['inner'][0]):
                l = self.L(u['inner'][0])
                n1 = flat(t)[1]
                if l.kind == 'var' and scalar(t): return LV('inc' if u['opcode'] == '++' else 'dec', t, l.code)
            if u['kind'] == 'ImplicitCastExpr' and u.get('castKind') == 'LValueToRValue':
                v = noparen(u['inner'][0])
                if v['kind'] == 'DeclRefExpr' and self.m.reps.get(self.tu.pkey.get(v['referencedDecl']['id'])) == 'ref': return LV('var', t, self.varname(v['referencedDecl']))
            p = self.E(n['inner'][0])
            if p.s is not None: p = Ex(self.strp(p), 100, p.t)
            return self.deref(p, t)
        if k == 'CompoundLiteralExpr':
            return LV('var', t, self.initexpr(n['inner'][0], t).c, rep='objval')
        if k == 'StringLiteral': return LV('str', t, n['value'])
        if k in ('ImplicitCastExpr', 'CStyleCastExpr') and n.get('castKind') in ('NoOp',): return self.L(n['inner'][0])
        if t[0] == 'rec':
            e = self.E(n); return LV('var', t, e.par(100), rep='objval')
        if k == 'PredefinedExpr': return LV('str', t, '""')
        raise NotImplementedError(f'lvalue {k} {n.get("L")}')

    def isobj(self, n):
        return self.isrecptr(self.T(n)) and self.m.reps.get(self.key(n)) != 'sptr'

    def memberbase(self, n):
        b = n['inner'][0]
        if n.get('isArrow'):
            u = noparen(b)
            v = u
            while v['kind'] in ('ImplicitCastExpr', 'ParenExpr') and v.get('castKind', 'LValueToRValue') in ('LValueToRValue', 'NoOp'): v = v['inner'][0]
            if v['kind'] == 'DeclRefExpr' and self.m.reps.get(self.tu.pkey.get(v['referencedDecl']['id'])) == 'ref': return self.varname(v['referencedDecl'])
            e = self.E(b)
            if e.rep == 'object': e = Ex(f'As<{self.cs(self.T(b)[1])}>({e.c})', 100, e.t, rep='obj')
            if e.t[0] == 'ptr' and (e.rep == 'obj' and e.pb is None): return e.par(100)
            l = self.deref(e, self.T(b)[1])
        else: l = self.L(b)
        if noparen(b)['kind'] == 'MemberExpr' and not noparen(b).get('name'): return self.memberbase(noparen(b))
        return self.read(l).par(100)

    def varname(self, d):
        if d['id'] in self.locals: return self.locals[d['id']]
        name = d['name']
        if name in self.stat.get(self.fname, {}): return self.stat[self.fname][name]
        k = self.fkey(name); self.want_global(name, k)
        return cid(k)

    def want_global(self, name, key):
        if key in self.m.emitted: return
        d = self.tu.top.get(name)
        if d is None: return
        defined = 'init' in d if d['kind'] == 'VarDecl' else body(d) is not None
        if d['kind'] == 'VarDecl' and not defined and d.get('storageClass') != 'extern': defined = True
        if defined: self.m.emitted.add(key); self.need.append(name)
        else: self.m.unresolved.add(name)

    def read(self, l):
        t = l.t
        if l.kind == 'var':
            isv = re.fullmatch(r'[@\w.]+', l.code) is not None or l.code.endswith(']')
            rep = l.rep
            if t[0] == 'ptr' and self.isrecptr(t) and rep != 'object': rep = 'sptr' if rep == 'sptr' else 'obj'
            if t[0] == 'ptr' and t[1][0] == 'fn': rep = 'obj'
            return Ex(l.code, 100, t, rep=rep, var=isv)
        if l.kind == 'inc': return Ex(f'{l.code}.Get()', 100, t)
        if l.kind == 'dec': return Ex(f'{l.code}.GetDec()', 100, t)
        if l.kind == 'str': return Ex(l.code, 100, t, s=l.code)
        b = l.base
        c = f'{b.par(100)}.V' if l.idx == '0' and not b.c.startswith('$') and not self.isspan(b.c) else f'{b.par(100)}[{self.istr(l.idx)}]'
        if b.c.startswith('$'): c = c[1:]
        rep = 'obj' if t[0] == 'ptr' and (self.isrecptr(t) or t[1][0] == 'fn') else None
        return Ex(c, 100, t, rep=rep, var=t[0] in ('ptr', 'rec'))

    def assign(self, l, v, op=None):
        """Code of the assignment (or compound assignment) and whether it is a primary expression."""
        if op:
            if l.kind == 'idx' and not (l.base.var or l.t[0] != 'int' and l.t[0] != 'flt' or l.t[:2] == ('int', 8) and not l.t[2]):
                self.m.warn.append(f'{self.fname}: compound store through a temporary, evaluated twice: {self.read(l).c}')
                return Ex(f'{l.base.par(100)}.Set({self.istr(l.idx)}, ({self.cs(l.t)})({self.read(l).c} {op} {v.par(OPP[op] + 1)}))', 100, l.t)
            if l.kind in ('inc', 'dec'): return Ex(f'{l.code}.{"PutOp" if l.kind == "inc" else "DecOp"}(({self.cs(l.t)})({l.code}.V {op} {v.par(OPP[op] + 1)}))', 100, l.t)
            return Ex(f'{self.read(l).c} {op}= {v.c}', 10, l.t)
        if l.kind == 'inc': return Ex(f'{l.code}.Put({v.c})', 100, l.t)
        if l.kind == 'dec': return Ex(f'{l.code}.PutDec({v.c})', 100, l.t)
        if l.t[0] == 'rec' and l.t[1] not in VALUESTRUCTS: return Ex(f'{self.read(l).c}.CopyFrom({v.c})', 100, l.t)
        if l.kind == 'idx' and scalar(l.t) and not l.base.var and not (l.t[0] == 'int' and l.t[1] == 8 and not l.t[2]):
            return Ex(f'{l.base.par(100)}.Set({self.istr(l.idx)}, {v.c})', 100, l.t)
        return Ex(f'{self.read(l).c} = {v.c}', 10, l.t)

    def coerce(self, e, t, rep=None, where=''):
        """Fits an expression to the representation of its destination."""
        if t[0] == 'ptr' or t[0] == 'arr':
            if e.nul: return Ex(self.default(t, rep), 100, t)
            if e.s is not None: return Ex(self.strp(e), 100, t)
            if t[1][0] == 'fn' : return e
            if self.isrecptr(t):
                if rep == 'sptr':
                    if e.rep == 'obj': return Ex(f'SPtr<{self.cs(t[1])}>.One({e.c})', 100, t, rep='sptr')
                elif e.rep == 'sptr':
                    if e.pb is not None and isinstance(e.po, (str, Ex)): return Ex(f'{e.pb.par(100)}[{self.istr(e.po)}]', 100, t, rep='obj')
                    if e.decay: self.m.warn.append(f'{self.fname}: array {e.c} decays to a pointer to its first element only; add its destination to sptr if it is indexed later')
                    return Ex(f'{e.par(100)}.Obj', 100, t, rep='obj')
            return e
        if t[0] == 'rec': return e
        e = self.I(e)
        if t[0] == 'int' and e.const is not None and e.lit: return Ex(lit(wrap(e.const, t), t), 100 if wrap(e.const, t) >= 0 else 90, t)
        return e

    def strp(self, e):
        c = f'S({self.csstring(e.s)})'
        return c if e.t[0] == 'arr' or e.t[1][:3] == ('int', 8, True) else c + '.U8()'

    @staticmethod
    def csstring(s):
        s = s[1:-1]
        s = re.sub(r'\\([0-7]{1,3})', lambda m: '\\u%04x' % int(m.group(1), 8), s)
        s = re.sub(r'\\x([0-9a-fA-F]{1,2})', lambda m: '\\u%04x' % int(m.group(1), 16), s)
        return '"' + s.replace('\\?', '?') + '"'

    def cast(self, e, t, explicit=False):
        """Integer/float conversion."""
        e = self.I(e); f = e.t
        if t[0] == 'int' and e.const is not None and isinstance(e.const, int):
            v = wrap(e.const, t)
            if e.lit or not e.sym or v != e.const: 
                if e.lit and v == e.const and t[1] <= 32 and t[2] and e.c[-1] not in 'uUlL': return Ex(e.c, e.p, t, const=v, lit=True)
                return Ex(lit(v, t), 100 if v >= 0 else 90, t, const=v, lit=True)
        if t == f: return e
        if t[0] == 'flt' and e.const is not None and e.lit and isinstance(e.const, int): return Ex(lit(e.const, t), 100 if e.const >= 0 else 90, t)
        if not explicit:
            if t[0] == 'int' and f[0] == 'int' and (t[1] > f[1] and (t[2] or not f[2])) : return Ex(e.c, e.p, t, const=e.const, sym=e.sym)
            if t[0] == 'flt' and (f[0] == 'int' or f[1] < t[1]): return Ex(e.c, e.p, t) if not (f[0] == 'int') else Ex(f'({csnum(t)}){e.par(90)}', 90, t)
        if f[0] == 'flt' and t[0] == 'int' and t[1] < 32: return Ex(f'({csnum(t)})(int){e.par(90)}', 90, t)
        return Ex(f'({csnum(t)}){e.par(91) if e.c.startswith("-") else e.par(90)}', 90, t)

    def folded(self, e, n):
        """Literal value for macro expansions that consist of literals only."""
        L = n.get('R')
        if e.const is None or not e.lit or not L or not L[4] or n['kind'] in ('IntegerLiteral', 'CharacterLiteral'): return e
        return Ex(lit(e.const, e.t), 100 if e.const >= 0 else 90, e.t, const=e.const, lit=True)

    def E(self, n):
        e = getattr(self, 'x_' + n['kind'], None)
        if e is None: raise NotImplementedError(f'{n["kind"]} at {n.get("L")}')
        return e(n)

    def x_ParenExpr(self, n): return self.E(n['inner'][0])
    def x_ConstantExpr(self, n): return self.E(n['inner'][0])
    def x_IntegerLiteral(self, n):
        t = self.T(n); v = int(n['value']); c = lit(v, t); L = n.get('R')
        if L and not L[4]:
            s = self.tu.text(L[0])[L[2]:L[3]]
            if re.fullmatch(r'0[xX][0-9a-fA-F]+[uUlL]*', s): c = re.sub(r'[uUlL]+$', '', s) + re.sub(r'^-?\d+', '', c)
        if re.match('0[xX]', c) and t == INT and v < 0: c = str(v)
        return Ex(c, 100, t, const=v, lit=True)
    def x_CharacterLiteral(self, n): v = wrap(n['value'], INT); return Ex(str(v), 100, INT, const=v, lit=True)
    def x_FloatingLiteral(self, n):
        t = self.T(n); v = n['value']
        if v in ('inf', '+Inf', 'Inf'): return Ex(csnum(t) + '.PositiveInfinity', 100, t)
        return Ex(v + ('f' if t[1] == 32 else '' if '.' in v or 'e' in v.lower() else 'd'), 100, t)
    def x_StringLiteral(self, n): return Ex(n['value'], 100, self.T(n), s=n['value'])
    def x_DeclRefExpr(self, n):
        d = n['referencedDecl']
        if d['kind'] == 'EnumConstantDecl':
            name = d['name']; v = self.tu.enums.get(name)
            if name.startswith('K_'): name = name[2:]
            self.want_enum(name, d)
            t = self.T(n)
            return Ex(name, 100, t, const=v, sym=True)
        if d['kind'] == 'FunctionDecl':
            nm = d['name']; k = self.fkey(nm); self.want_global(nm, k)
            return Ex(cid(k), 100, self.T(n), rep='obj')
        return self.read(self.L(n))
    def want_enum(self, name, d):
        if name in self.m.emitted:
            # Another file may define a constant of this name with another value; consts() compares them.
            if self.m.base and name in self.m.base.emitted and (name not in CLIB or name in OWNED): self.m.extconst.add((name, self.tu.path))
            return
        self.m.emitted.add(name)
        if name in self.tu.local: self.m.delcode.append(f'public const int {name} = {self.tu.local[name]};'); return
        self.m.extconst.add((name, self.tu.path))
    x_MemberExpr = x_ArraySubscriptExpr = x_CompoundLiteralExpr = lambda self, n: self.read(self.L(n))
    def x_PredefinedExpr(self, n): return Ex('""', 100, self.T(n), s='""')
    def x_ImplicitValueInitExpr(self, n): t = self.T(n); return Ex(self.default(t), 100, t, const=0 if t[0] == 'int' else None, lit=t[0] == 'int', nul=t[0] == 'ptr')
    def x_OffsetOfExpr(self, n): return Ex('0', 100, ULONG, const=0, lit=True)

    def sizeof(self, t):
        if t[0] == 'int' or t[0] == 'flt': return t[1] // 8
        if t[0] == 'arr': return t[2] * self.sizeof(t[1])
        return 1  # structs and pointers are counted in elements

    def x_UnaryExprOrTypeTraitExpr(self, n):
        t = self.types_arg(n); v = self.sizeof(t)
        return Ex(f'{v}UL', 100, ULONG, const=v, lit=True)
    def types_arg(self, n): return self.tu.types.parse(n['argType']['qualType']) if 'argType' in n else self.T(noparen(n['inner'][0]))

    def x_ImplicitCastExpr(self, n, explicit=False):
        if self.T(n)[0] in ('cstr', 'cfac'): return self.E(n['inner'][0])
        ck = n.get('castKind'); i = n['inner'][0]; t = self.T(n)
        if ck in ('LValueToRValue', 'NoOp', 'BuiltinFnToFnPtr', 'FunctionToPointerDecay', 'AtomicToNonAtomic', 'LValueBitCast'):
            e = self.E(i)
            if ck == 'FunctionToPointerDecay': return Ex(e.c, e.p, t, rep='obj')
            if explicit and ck == 'NoOp' and scalar(t) and scalar(e.t) and e.const is None: return self.cast(e, t, explicit)
            return e
        if ck == 'ToVoid':
            e = self.E(i); return e
        if ck in ('IntegralCast', 'IntegralToFloating', 'FloatingToIntegral', 'FloatingCast'):
            r = self.cast(self.E(i), t, explicit)
            return self.folded(r, n) if explicit else r
        if ck in ('IntegralToBoolean', 'PointerToBoolean', 'FloatingToBoolean'): return self.cond(i)
        if ck == 'NullToPointer': return Ex('default', 100, t, nul=True)
        if ck == 'ArrayToPointerDecay':
            e = self.E(i)
            if e.s is not None: return Ex(e.c, 100, t, s=e.s)
            r = Ex(e.c, e.p, t, rep='sptr' if flat(t[1])[0][0] == 'rec' else None, decay=e.t[0] == 'arr' and e.t[2] != 1, var=e.var or e.c[-1:] == ']' or re.fullmatch(r'[@\w.$]+', e.c) is not None)
            # an element of a nested array is a sum on the outer pointer
            l = self.L(i) if noparen(i)['kind'] in ('ArraySubscriptExpr', 'UnaryOperator') else None
            if l and l.kind == 'idx':
                b = l.base
                if l.idx == '0': return Ex(b.c, b.p, t, rep=r.rep, pb=b, po='0', var=b.var)
                return Ex(f'{b.par(70)} + {self.istr(l.idx, 71)}', 70, t, rep=r.rep, pb=b, po=l.idx)
            return r
        if ck == 'BitCast': return self.bitcast(self.E(i), t, i)
        if ck == 'IntegralToPointer': return Ex('default', 100, t, nul=True)
        if ck == 'PointerToIntegral': e = self.E(i); return Ex(f'(ulong){e.par(100)}.O' if t[1] == 64 and not t[2] else f'{e.par(100)}.O', 90 if t[1] == 64 and not t[2] else 100, t)
        raise NotImplementedError(f'cast {ck} {n.get("L")}')
    def x_CStyleCastExpr(self, n): return self.x_ImplicitCastExpr(n, True)

    def bitcast(self, e, t, n):
        c = strip(n)
        if e.nul: return Ex('default', 100, t, nul=True)
        if t[1][0] == 'fn': return e
        if c['kind'] == 'CallExpr' and t != ('ptr', VOID):
            f = strip(c['inner'][0]); nm = f.get('referencedDecl', {}).get('name')
            if nm in ALLOC: return self.alloc(nm, [self.E(a) for a in c['inner'][1:]], t, c['inner'][1:])
        if e.t[0] != 'ptr': return e
        d = flat(t[1])[0]; s = flat(e.t[1])[0] if e.t[0] == 'ptr' else e.t
        if e.s is not None: e = Ex(self.strp(e), 100, e.t)
        if d == s: return Ex(e.c, e.p, t, rep=e.rep, pb=e.pb, po=e.po, var=e.var)
        if d[0] == 'rec' and (e.rep == 'object'): return Ex(f'As<{self.cs(d)}>({e.c})', 100, t, rep='obj')
        if d[0] == 'ptr' and s[0] == 'ptr' and scalar(flat(d[1])[0]) and scalar(flat(s[1])[0]) and self.cs(d) != self.cs(s): return Ex(f'ptrs_{self.cs(d)}({e.c})', 100, t)
        if s[0] in ('rec', 'ptr') and d[0] == 'void': return Ex(e.c, e.p, e.t, rep=e.rep if s[0] == 'rec' else None, pb=e.pb, po=e.po, var=e.var)
        if s == VOID and d == VOID: return e
        if s == VOID and e.rep == 'object' and d == ('int', 8, False): return Ex(f'Unbox({e.c})', 100, t)
        if s == VOID and e.rep == 'object': return Ex(f'Unbox({e.c}).{pnum(d)[1:]}()' if scalar(d) else f'({self.cs(t)}){e.par(90)}', 100 if scalar(d) else 90, t)
        if d[0] in ('rec', 'ptr') or s[0] in ('rec', 'ptr'):
            if d[0] == 'rec' and s == VOID or d[0] == 'ptr' and s == VOID: self.m.warn.append(f'{self.fname}: cast of {e.c} to {t}')
            return Ex(e.c, e.p, t, rep=e.rep)
        d = ('int', 8, False) if d == VOID else d; s = ('int', 8, False) if s == VOID else s
        if d == s: return Ex(e.c, e.p, t, pb=e.pb, po=e.po, var=e.var)
        return Ex(f'{e.par(100)}.{pnum(d)[1:]}()', 100, t)

    def alloc(self, nm, a, t, nodes=None):
        d = flat(t[1])[0]
        ty = self.cs(t, 'sptr')
        size = 1 if d[0] in ('rec', 'ptr') else None
        def i(e): return self.istr(self.idxc(e))
        old = f'{a[0].c}, ' if 'realloc' in nm else ''
        if 'realloc' in nm:
            if a[0].nul: old = 'default, '
            elif a[0].s is None and scalar(d): old = self.bitcast(a[0], t, {'kind': ''}).c + ', '
            a = a[1:]
        if nm == 'av_fast_realloc':
            x = strip(nodes[1]); x = noparen(x['inner'][0]) if x['kind'] == 'UnaryOperator' and x['opcode'] == '&' else None
            if x is not None and x['kind'] in ('DeclRefExpr', 'MemberExpr') and self.m.reps.get(self.key(x)) != 'box': a[0].c = 'ref ' + self.read(self.L(x)).c
            elif x is None and self.refof(nodes[1]): a[0].c = self.refof(nodes[1])
            return Ex(f'{ty}.FastRealloc({old}{a[0].c}, {i(a[1])})', 100, t, rep='sptr' if d[0] == 'rec' else None)
        if nm == 'av_memdup': return Ex(f'{ty}.Dup({a[0].c}, {i(a[1])})', 100, t)
        cnt = i(a[0]) if len(a) == 1 or a[1].const == 1 and a[1].lit else f'(long){self.I(a[0]).par(90)} * {i(a[1])}'
        if len(a) == 2 and a[0].const == 1 and a[0].lit: cnt = i(a[1])
        if d[0] == 'rec' and d[1] not in VALUESTRUCTS and cnt == '1' and not old: return Ex(f'new {self.cs(d)}()', 100, t, rep='obj')
        return Ex(f'{ty}.{"Realloc" if old else "Alloc"}{"Refs" if self.isrecptr(d) else ""}({old}{cnt})', 100, t, rep='sptr' if d[0] == 'rec' else None)

    def x_UnaryOperator(self, n):
        op = n['opcode']; i = n['inner'][0]; t = self.T(n)
        if op == '&':
            x = noparen(i)
            if x['kind'] == 'DeclRefExpr' and x['referencedDecl']['kind'] == 'FunctionDecl': return self.E(i)
            l = self.L(i)
            if l.kind == 'idx':
                rep = 'sptr' if flat(l.t)[0][0] == 'rec' else None
                b = l.base
                if l.idx == '0': return Ex(b.c, b.p, t, rep=rep, pb=b, po='0', var=b.var)
                return self.padd(Ex(b.c, b.p, t, rep=rep, var=b.var), l.idx, '+', ('ptr', VOID)) if False else Ex(f'{b.par(70)} + {self.istr(l.idx, 71)}', 70, t, rep=rep, pb=b, po=l.idx)
            if l.t[0] == 'arr': return Ex(l.code, 100, t, rep='sptr' if flat(l.t)[0][0] == 'rec' else None, var=True)
            if l.t[0] == 'rec' and l.t[1] not in VALUESTRUCTS: return Ex(l.code, 100, t, rep='obj')
            self.m.warn.append(f'{self.fname}: address of {l.code}')
            return Ex('&' + l.code, 90, t)
        if op == '*':
            return self.read(self.L(n))
        if op in ('++', '--'):
            l = self.L(i); post = n.get('isPostfix')
            if l.kind == 'idx' and scalar(l.t) and not l.base.var and not (l.t[:2] == ('int', 8) and not l.t[2]):
                return Ex(f'{l.base.par(100)}.Set({self.istr(l.idx)}, ({self.cs(l.t)})({self.read(l).c} {op[0]} 1))', 100, t)
            if l.kind in ('inc', 'dec'): return Ex(f'{l.code}.PutOp(({self.cs(l.t)})({l.code}.V {op[0]} 1))', 100, t)
            c = self.read(l).c
            if t[0] == 'ptr' and t[1][0] == 'arr': return Ex(f'{c} {op[0]}= {flat(t[1])[1]}', 10, t, rep='sptr')
            rep = 'sptr' if self.isrecptr(t) else None
            return Ex(c + op if post else op + c, 100 if post else 90, t, rep=rep)
        if op == '!':
            c = self.cond(i)
            if m := re.fullmatch(r'(.*) != (0|null)', c.c):
                if c.p == 45: return Ex(f'{m.group(1)} == {m.group(2)}', 45, INT, b=True)
            if m := re.fullmatch(r'!(.*\.IsNull)', c.c):
                if c.p == 90: return Ex(m.group(1), 100, INT, b=True)
            if c.c in ('true', 'false'): return Ex('false' if c.c == 'true' else 'true', 100, INT, b=True)
            return Ex('!' + c.par(90), 90, INT, b=True)
        e = self.I(self.E(i))
        if op == '+': return e
        if op == '__extension__': return e
        c = None
        if e.const is not None and isinstance(e.const, int): c = wrap(-e.const if op == '-' else ~e.const, t)
        if op == '-' and t[0] == 'int' and not t[2]:
            return Ex(f'0u - {e.par(71)}' if t[1] == 32 else f'0UL - {e.par(71)}', 70, t) if c is None else Ex(lit(c, t), 100, t, const=c, lit=e.lit)
        if e.lit and op == '-': return Ex(lit(c, t), 90, t, const=c, lit=True)
        return Ex(op + (e.par(91) if e.c[0] in '-+' else e.par(90)), 90, t, const=c, lit=e.lit and c is not None, sym=e.sym)

    def x_BinaryOperator(self, n):
        op = n['opcode']; a, b = n['inner']; t = self.T(n)
        if op == '=':
            l = self.L(a); 
            if l.t[0] == 'rec' and noparen(b)['kind'] == 'InitListExpr': v = self.initexpr(noparen(b), l.t)
            else: v = self.E(b)
            if self.isrecptr(l.t) and l.kind == 'idx': v = self.coerce(v, l.t, 'obj')
            else: v = self.coerce(v, l.t, l.rep)
            r = self.assign(l, v)
            r.rep = l.rep if l.kind == 'var' else None
            if self.isrecptr(l.t) and r.rep is None: r.rep = 'obj'
            if l.t[0] == 'rec': r.rep = 'objval'
            return r
        if op == ',':
            x, y = self.E(a), self.I(self.E(b))
            return Ex(f'Seq({self.I(x).c}, {y.c})', 100, t, rep=y.rep)
        if op in ('&&', '||'):
            x, y = self.cond(a), self.cond(b); p = OPP[op]
            return Ex(f'{x.par(p)} {op} {y.par(p + 1)}', p, INT, b=True)
        x, y = self.E(a), self.E(b)
        if op in ('==', '!=', '<', '>', '<=', '>='):
            if x.t[0] in ('ptr', 'fn') or y.t[0] in ('ptr', 'fn'):
                if x.nul: x, y = y, x
                if y.nul:
                    r = self.nonzero(x)
                    if op == '!=': return r
                    return Ex(r.c[1:], 100, INT, b=True) if r.c.startswith('!') else Ex(r.c.replace(' != null', ' == null'), 45, INT, b=True)
                if x.rep == 'sptr' and y.rep == 'obj': x = self.coerce(x, x.t, 'obj')
                elif x.rep == 'obj' and y.rep == 'sptr': y = self.coerce(y, y.t, 'obj')
                dx, dy = flat(x.t[1])[0], flat(y.t[1])[0]
                if VOID in (dx, dy) and scalar(dx) + scalar(dy): x, y = [Ex(f'{q.par(100)}.U8()', 100, q.t) if scalar(d) else q for q, d in ((x, dx), (y, dy))]
            else: x, y = self.I(x), self.I(y)
            p = OPP[op]
            return Ex(f'{x.par(p)} {op} {y.par(p + 1)}', p, INT, b=True)
        if x.s is not None: x = Ex(self.strp(x), 100, x.t)
        if t[0] == 'ptr':
            if x.t[0] != 'ptr': x, y = y, x
            return self.padd(x, self.idxc(y), op, t)
        if x.t[0] == 'ptr' and y.t[0] == 'ptr':
            st = flat(x.t[1])[1] if x.t[1][0] == 'arr' else 1
            if x.rep == 'obj': self.m.warn.append(f'{self.fname}: difference of object pointers')
            return Ex(f'{x.par(70)} - {y.par(71)}' if st == 1 else f'({x.par(70)} - {y.par(71)}) / {st}', 70 if st == 1 else 80, t)
        return self.folded(self.arith(op, self.I(x), self.I(y), t), n)

    def arith(self, op, x, y, t):
        p = OPP[op]; c = None
        if t[0] == 'int' and isinstance(x.const, int) and isinstance(y.const, int):
            a, b = x.const, y.const
            try:
                c = wrap({'+': lambda: a + b, '-': lambda: a - b, '*': lambda: a * b, '/': lambda: abs(a) // abs(b) * (1 if (a < 0) == (b < 0) else -1), '%': lambda: abs(a) % abs(b) * (-1 if a < 0 else 1),
                          '<<': lambda: a << b, '>>': lambda: a >> b, '&': lambda: a & b, '|': lambda: a | b, '^': lambda: a ^ b}[op](), t)
            except (ZeroDivisionError, ValueError): pass
        if op in ('<<', '>>'):
            if y.t[1] == 64 or y.t == UINT: y = self.cast(y, INT) if y.const is None or not y.lit else Ex(str(y.const), 100, INT)
            if x.lit and y.const is not None and c is not None and x.t[1] <= 32 and t[1] == 32 and op == '<<' and not fits(x.const << y.const, t): return Ex(lit(c, t), 100 if c >= 0 else 90, t, const=c, lit=True)
        elif c is not None and x.lit and y.lit and op in '+-*' and not fits({'+': x.const + y.const, '-': x.const - y.const, '*': x.const * y.const}[op], t): return Ex(lit(c, t), 100 if c >= 0 else 90, t, const=c, lit=True)
        return Ex(f'{x.par(p)} {op} {y.par(p + 1) if not y.c.startswith("-") else y.par(91)}', p, t, const=c, lit=x.lit and y.lit and c is not None, sym=x.sym or y.sym)

    def x_CompoundAssignOperator(self, n):
        op = n['opcode'][:-1]; a, b = n['inner']; l = self.L(a); v = self.E(b); t = l.t
        if t[0] == 'ptr':
            i = self.scale(self.idxc(v), flat(t[1])[1] if t[1][0] == 'arr' else 1)
            c = self.read(l).c
            return Ex(f'{c} {op}= {self.istr(i)}', 10, t, rep='sptr' if self.isrecptr(t) else None)
        v = self.I(v)
        ct = self.tu.types.parse(n['computeLHSType']['qualType']) if n['computeLHSType']['qualType'] not in self.tu.types.typedefs or True else None
        if t[0] == 'flt': return self.assign(l, v, op) if v.t[0] == 'flt' and v.t[1] <= t[1] or v.t[0] == 'int' and False else self.assign2(l, v, op, t, ct)
        if ct[0] == 'flt': return self.assign2(l, v, op, t, ct)
        pt = t if t[1] >= 32 else INT
        if op in ('<<', '>>'):
            if v.t[1] == 64 or v.t == UINT: v = Ex(str(v.const), 100, INT) if v.lit and v.const is not None else self.cast(v, INT)
            return self.assign(l, v, op)
        if op in ('/', '%') and (ct != pt or t[1] < 32): return self.assign2(l, v, op, t, ct)
        if t[1] < 32: return self.assign(l, self.cast(v, t), op)
        if v.lit and v.const is not None: v = Ex(lit(wrap(v.const, pt), pt), 100 if wrap(v.const, pt) >= 0 else 90, pt)
        elif v.t != pt and not (v.t[1] < pt[1] and (pt[2] or not v.t[2])): v = self.cast(v, pt)
        return self.assign(l, v, op)

    def assign2(self, l, v, op, t, ct):
        cur = self.read(l)
        if l.kind in ('inc', 'dec'): self.m.warn.append(f'{self.fname}: mixed-type compound on *p++')
        r = self.arith(op, self.cast(cur, ct), self.cast(v, ct), ct)
        return self.assign(l, self.cast(r, t))

    def x_ConditionalOperator(self, n):
        c, a, b = n['inner']; t = self.T(n)
        c, a, b = self.cond(c), self.E(a), self.E(b)
        if a.b and b.b: return Ex(f'{c.par(28)} ? {a.par(28)} : {b.par(20)}', 20, INT, b=True)
        rep = None
        if t[0] == 'ptr':
            if t[1][0] == 'fn': rep = 'obj'
            if self.isrecptr(t): rep = 'sptr' if 'sptr' in (a.rep, b.rep) and 'obj' not in (a.rep, b.rep) else 'obj'
            ty = self.cs(t, rep)
            a, b = [Ex(f'default({ty})' if rep == 'sptr' or not self.isrecptr(t) else 'null', 100, t) if x.nul else self.coerce(x, t, rep) for x in (a, b)]
        else:
            a, b = self.I(a), self.I(b)
            if t[0] == 'int' and a.t != b.t: pass
        m = re.fullmatch(r'(.+) ([<>]) (.+)', c.c)
        if m and c.p == 50 and a.t == b.t and a.t[0] == 'int' and a.t[1] >= 32 and 'Get()' not in c.c:
            x, y = m.group(1), m.group(3)
            if x == a.c and y == b.c or x == b.c and y == a.c:
                mx = (m.group(2) == '>') == (x == a.c)
                return Ex(f'{"imax" if mx else "imin"}({x}, {y})', 100, t)
        return Ex(f'{c.par(28)} ? {a.par(28)} : {b.par(20)}', 20, t, rep=rep)

    def x_BinaryConditionalOperator(self, n):
        t = self.T(n); a = self.E(n['inner'][0]); b = self.E(n['inner'][-1])
        return Ex(f'Elvis({self.I(a).c}, {self.I(b).c})', 100, t, rep=a.rep)
    def x_OpaqueValueExpr(self, n): return self.E(n['inner'][0])
    def x_StmtExpr(self, n): raise NotImplementedError(f'statement expression {n.get("L")}')
    def x_VAArgExpr(self, n): return Ex('0', 100, self.T(n))
    def x_InitListExpr(self, n): return self.initexpr(n, self.T(n)) if self.T(n)[0] in ('rec', 'arr') else self.E(n['inner'][0])

    def isspan(self, c):
        """Constant tables that are only indexed are spans, which have no V."""
        return c in self.m.spans

    def refof(self, a, strict=True):
        """`ref x` for &x."""
        s = strip(a)
        if s['kind'] == 'UnaryOperator' and s['opcode'] == '&':
            l = self.L(s['inner'][0]); return 'ref ' + self.read(l).c
        if s['kind'] == 'DeclRefExpr' and self.m.reps.get(self.tu.pkey.get(s['referencedDecl']['id'])) == 'ref': return 'ref ' + self.varname(s['referencedDecl'])
        return None

    def x_CallExpr(self, n):
        f = strip(n['inner'][0]); args = n['inner'][1:]; t = self.T(n); m = self.m
        if f['kind'] == 'DeclRefExpr' and f['referencedDecl']['kind'] == 'FunctionDecl':
            name = f['referencedDecl']['name']; k = self.fkey(name)
            self.want_global(name, k)
            if name == '__builtin_expect': return self.E(args[0])
            if name == '__builtin_constant_p': return Ex('0', 100, INT, const=0, lit=True)
            if name == '__builtin_unreachable': return Ex('throw new System.InvalidOperationException()', 5, VOID)
            if name in ('av_freep', 'av_free'):
                s = strip(args[0])
                x = s['inner'][0] if s['kind'] == 'UnaryOperator' and s['opcode'] == '&' and name == 'av_freep' else None
                if x is None and name == 'av_freep': c = self.refof(args[0]); return Ex(f'av_freep({c or self.E(args[0]).c})', 100, VOID)
                if x is None:
                    if s['kind'] == 'CallExpr' or self.T(s)[0] != 'ptr': return Ex('', 100, VOID)
                    return Ex(f'av_free({self.E(args[0]).c})', 100, VOID)
                l = self.L(x); lt = self.T(x); old = self.E(x)
                d = self.default(lt, l.rep if l.kind == 'var' else 'obj')
                r = self.assign(l, Ex(d if d == 'null' else f'av_freed({old.c})', 100, lt)); r.t = VOID; return r
            if name in ('av_reallocp', 'av_reallocp_array'):
                x = strip(args[0]); x = x['inner'][0] if x['kind'] == 'UnaryOperator' and x['opcode'] == '&' else None
                if x is None: raise NotImplementedError('av_reallocp of a pointer to a pointer')
                l = self.L(x); lt = self.T(x); old = self.E(x)
                old.rep = l.rep
                r = self.assign(l, self.alloc('av_realloc', [old] + [self.E(a) for a in args[1:]], lt))
                return Ex(f'ok0({r.c})', 100, t)
            if name in ALLOC: return self.alloc(name, [self.E(a) for a in args], t, args)
            if name in ('memset', 'memcpy', 'memmove'):
                return self.mem(name, args)
            ext = ('p', k, 0) not in m.allparams and not any(q[1] == k for q in ()) and k not in m.fnames
            if self.tu.le and name in LEBITS: k = 'LE_' + k
            out = []
            for i, a in enumerate(args):
                ta = self.T(a)
                if m.reps.get(('p', k, i)) == 'ref':
                    r = self.refof(a)
                    if r is None: m.warn.append(f'{self.fname}: argument {i} of {k} should be a reference'); r = self.E(a).c
                    out.append(r); continue
                if not ext and strip(a)['kind'] == 'StringLiteral' and self.funcparam(name, i) == ('cstr',): out.append(self.csstring(self.E(a).s)); continue
                if ext and ta[0] == 'ptr' and not self.isrecptr(ta) or ext and name in REFVOID:
                    s = strip(a)
                    if (s['kind'] == 'UnaryOperator' and s['opcode'] == '&' and s.get('asref') or s['kind'] == 'DeclRefExpr') and self.extref(k, self.T(s), s, i):
                        r = self.refof(a)
                        if r: out.append(r); continue
                e = self.E(a)
                if name == 'cbs_subs' and i > 1: out.append(self.cast(e, INT).c); continue
                if ext and e.s is not None: out.append(self.csstring(e.s)); continue
                if ext and not e.nul and ta[0] == 'ptr' and ta[1][0] == 'ptr' and i < len(CLIBSIG.get(k, ())) and any(x.startswith('ref ') for x in CLIBSIG[k][i]): out.append(f'ref {e.par(100)}.V'); continue
                out.append(self.coerce(e, ta, m.reps.get(('p', k, i)) if not ext else 'sptr' if clibsptr(k, i) else 'obj').c)
            if any(m.reps.get(('p', k, i)) == 'ref' for i in range(len(args))): self.signs(name, k, args)
            c = f'{cid(k)}({", ".join(out)})'
            rep = None
            if self.isrecptr(t): rep = m.reps.get(('ret', k)) or 'obj'
            if k == 'av_refstruct_alloc_ext': rep = 'object'
            if k == 'av_refstruct_ref':
                e = self.E(args[0])
                return Ex(c, 100, t if e.rep == 'object' else e.t, rep=e.rep)
            return Ex(c, 100, t, rep=rep)
        e = self.E(n['inner'][0]); sig = self.sig(self.T(n['inner'][0]))
        out = []
        for i, a in enumerate(args): out.append(self.coerce(self.E(a), self.T(a), m.reps.get(('sig', sig, i))).c)
        return Ex(f'{e.par(100)}({", ".join(out)})', 100, t, rep='obj' if self.isrecptr(t) else None)

    def funcparam(self, name, i):
        d = self.tu.top.get(name); ps = params(d) if d else []
        return self.T(ps[i]) if i < len(ps) else None

    def signs(self, name, k, args):
        """`ref` needs the exact type: adds an overload where C passes `unsigned *` for `int *` or the reverse."""
        d = self.tu.top.get(name); m = self.m
        if d is None: return
        ps = params(d); bad = {}
        for i, a in enumerate(args[:len(ps)]):
            if m.reps.get(('p', k, i)) != 'ref': continue
            pt = self.T(ps[i]); at = self.T(strip(a))
            if pt[0] == at[0] == 'ptr' and pt != at and pt[1][0] == at[1][0] == 'int': bad[i] = (at[1], pt[1])
        if not bad: return
        key = (k, tuple(sorted(bad.items())))
        if key in m.overloads: return
        m.overloads.add(key)
        ft = self.tu.types.parse(d['type']['qualType'])[1]; sig, call, pre, post = [], [], [], []
        for i, p in enumerate(ps):
            t = self.T(p); rep = m.reps.get(('p', k, i))
            if i in bad:
                a, b = bad[i]; sig.append(f'ref {csnum(a)} p{i}'); pre.append(f'var t{i} = ({csnum(b)})p{i};'); post.append(f'p{i} = ({csnum(a)})t{i};'); call.append(f'ref t{i}')
            elif rep == 'ref': sig.append(f'ref {self.cs(t[1])} p{i}'); call.append(f'ref p{i}')
            else: sig.append(f'{self.cs(t, rep)} p{i}'); call.append(f'p{i}')
        ret = self.cs(ft, m.reps.get(('ret', k)))
        m.delcode.append(f'public {ret} {cid(k)}({", ".join(sig)}) {{ {" ".join(pre)} {"var r = " if ret != "void" else ""}{cid(k)}({", ".join(call)}); {" ".join(post)}{" return r;" if ret != "void" else ""} }}')

    def mem(self, name, args):
        a = [self.E(x) for x in args]
        d = a[0]; e = flat(d.t[1])[0] if d.t[0] == 'ptr' else d.t
        cnt = self.istr(self.idxc(a[2]))
        if d.rep == 'object' and name != 'memset' and self.isrecptr(a[1].t): d = Ex(f'As<{self.cs(a[1].t[1])}>({d.c})', 100, a[1].t, rep='obj'); e = a[1].t[1]
        elif d.rep == 'object': d = Ex(f'((ICStruct){d.par(90)})', 100, d.t, rep='obj')
        if e[0] in ('rec', 'ptr'):
            sfx = 'P' if e[0] == 'ptr' or e[1] in VALUESTRUCTS else 'S'
            if d.rep == 'obj': return Ex(f'{d.par(100)}.Clear()' if name == 'memset' else f'{d.par(100)}.CopyFrom({self.coerce(a[1], a[1].t, "obj").c})', 100, VOID)
            v = self.I(a[1]) if name == 'memset' else self.coerce(a[1], d.t, 'sptr') if e[0] == 'rec' and a[1].rep == 'obj' else self.I(a[1])
            return Ex(f'{name}{sfx}({d.c}, {v.c}, {cnt})', 100, VOID)
        if name != 'memset':
            s = a[1]
            if s.s is not None: s = Ex(self.strp(s), 100, s.t)
            if flat(s.t[1])[0][0] in ('rec',): self.m.warn.append(f'{self.fname}: memcpy from struct')
            return Ex(f'{name}({self.u8(d)}, {self.u8(s)}, {cnt})', 100, d.t)
        return Ex(f'memset({self.u8(d)}, {self.cast(a[1], INT).c}, {cnt})', 100, d.t)

    def u8(self, e):
        s = flat(e.t[1])[0]
        return e.c if s in (VOID, ('int', 8, False)) or not scalar(s) else f'{e.par(100)}.U8()'

    # ---- initialisers -------------------------------------------------------------------------------------------------------------
    def initlist(self, n, t):
        """Elements of an array initialiser, padded; None = zero."""
        items = n.get('array_filler', [None])[1:] if 'array_filler' in n else n.get('inner', [])
        return items

    def flatvals(self, n, t, out):
        """Flattens numeric array initialisers into C# literals."""
        if t[0] == 'arr':
            n = noparen(n)
            if n['kind'] == 'StringLiteral':
                v = eval('b' + n['value']) if n['value'].isascii() else n['value'][1:-1].encode('latin1')
                out += [str(wrap(c, t[1])) for c in v[:t[2]]] + ['0'] * (t[2] - len(v)); return
            items = self.initlist(n, t) if n['kind'] == 'InitListExpr' else []
            for c in items: self.flatvals(c, t[1], out)
            z = self.zeros(t[1])
            for _ in range(t[2] - len(items)): out += z
        elif n['kind'] == 'ImplicitValueInitExpr': out.append(self.default(t))
        else: out.append(self.initval(n, t))
    def zeros(self, t):
        if t[0] == 'arr': return self.zeros(t[1]) * t[2]
        return [self.default(t) if t[0] != 'rec' or t[1] in VALUESTRUCTS else f'new {t[1]}()']

    def initval(self, n, t, rep=None):
        if t == ('cfac',):
            a = strip(n)
            return f'static () => new {self.cs(self.types_arg(a))}()' if a['kind'] == 'UnaryExprOrTypeTraitExpr' else 'null'
        if t[0] == 'rec': return self.initexpr(n, t).c
        if n['kind'] == 'InitListExpr' and scalar(t): n = n['inner'][0]
        e = self.E(n)
        if t[0] == 'ptr' and t[1][:2] == ('int', 8) and t[1][2] and e.s is not None and self.apistr: return self.csstring(e.s)
        if t[0] == 'int' and e.const is not None and not e.sym and isinstance(e.const, int): return lit(wrap(e.const, t), t) if t[1] >= 32 else str(wrap(e.const, t))
        return self.coerce(e, t, rep if rep else 'obj' if self.isrecptr(t) else None).c

    def initexpr(self, n, t):
        """`new T { ... }` for a struct initialiser."""
        n = noparen(n)
        if n['kind'] != 'InitListExpr': return self.E(n)
        if t[0] == 'arr':
            v = []; self.flatvals(n, t, v)
            return Ex(f'{self.cs(t)}.Of([{", ".join(v)}])', 100, t, rep='sptr', var=True)
        rec = t[1]; api = rec in APISTRUCTS
        parts = []; items = n.get('inner', [])
        old = getattr(self, 'apistr', False); self.apistr = api
        for (fn, ft), v in zip(self.initfields(rec, n), items):
            if v is None or v['kind'] == 'ImplicitValueInitExpr': continue
            if not fn:
                sub = self.initexpr(v, ft).c
                m = re.fullmatch(r'new \w+ \{ (.*) \}', sub, re.S)
                if m: parts.append(m.group(1))
                continue
            if fn == 'priv_class': parts += self.options(v); continue
            if fn == 'codec_tag' and rec == 'AVInputFormat': continue
            if fn == 'codec_tag' and rec == 'AVOutputFormat':
                names = []
                walk(v, lambda x, p: names.append(x['referencedDecl']['name']) if x['kind'] == 'DeclRefExpr' else None)
                lists = [strip(c)['referencedDecl']['name'] for nm in names if nm in self.tu.top for i in self.tu.top[nm].get('inner', []) if i['kind'] == 'InitListExpr' for c in i['inner'] if strip(c)['kind'] == 'DeclRefExpr']
                names = {'ff_ast_codec_tags_list': ['ff_codec_ast_tags'], 'ff_rso_codec_tags_list': ['ff_codec_rso_tags'], 'ff_voc_codec_tags_list': ['ff_voc_codec_tags']}.get(names[0], names)
                for nm in names: self.want_global(nm, nm) if nm in self.tu.top else None
                parts.append(f'codec_tag = SPtr<SPtr<AVCodecTag>>.Of([{", ".join(names)}, default])'); continue
            if fn == 'priv_data_size':
                a = strip(v)
                if a['kind'] == 'UnaryExprOrTypeTraitExpr': parts.append(f'new_priv = static () => new {self.cs(self.types_arg(a))}()')
                continue
            if ft[0] in ('ptr', 'arr') and ft[1][0] == 'ptr' and False: pass
            c = self.initval(v, ft, 'sptr' if fn == 'ch_layouts' else self.m.reps.get(('f', rec, fn))) if ft[0] != 'arr' else self.initexpr(v, ft).c
            if ft[0] == 'arr' and noparen(v)['kind'] == 'StringLiteral':
                vals = []; self.flatvals(v, ft, vals); c = f'{self.cs(ft)}.Of([{", ".join(vals)}])'
            if c in ('0', 'default', 'null', '0u', '0UL', '0L'): continue
            if self.m.reps.get(('f', rec, fn)) == 'box': c = f'{self.cs(("ptr", ft))}.Of([{c}])'
            parts.append(f'{cid(fn)} = {c}')
        self.apistr = old
        return Ex(f'new {self.cs(t)} {{ {", ".join(parts)} }}' if parts else f'new {self.cs(t)}()', 100, t)

    def initfields(self, rec, n):
        d = self.tu.top.get('struct ' + rec)
        fs = [(c.get('name'), self.T(c)) for c in d.get('inner', []) if c['kind'] == 'FieldDecl']
        if d.get('tagUsed') == 'union':
            f = n.get('field') or n.get('unionField')
            if f: return [(f.get('name'), self.tu.T(f))] if f.get('name') else [(None, self.T(f))]
            return fs[:1]
        return fs

    def options(self, v):
        """AVClass.option: the table is emitted as AVOption[]."""
        s = strip(v)
        if s['kind'] == 'CompoundLiteralExpr': # (const AVClass[1]){{ ... }}
            cl = {'init': 'c', 'inner': [strip(strip(s['inner'][0])['inner'][0])]}
        elif s['kind'] != 'UnaryOperator': return []
        else:
            name = strip(s['inner'][0])['referencedDecl']['name']
            cl = self.tu.top.get(name)
        if not cl or 'init' not in cl: # the class is in another file of the module
            o = next((t for t in self.m.trs if 'init' in t.tu.top.get(name, ())), None)
            return o.options(v) if o and o is not self else []
        il = next((c for c in cl.get('inner', []) if c['kind'] == 'InitListExpr'), None)
        if il is None: return []
        o = next((strip(c) for c in il['inner'] if strip(c)['kind'] == 'DeclRefExpr' and strip(c)['referencedDecl']['name'] != 'av_default_item_name' and strip(c)['referencedDecl']['kind'] == 'VarDecl'), None)
        if o is None: return []
        tab = self.tu.top[o['referencedDecl']['name']]
        rows = self.initlist(next(c for c in tab['inner'] if c['kind'] == 'InitListExpr'), None)
        out = []
        for r in rows:
            f = r.get('inner', [])
            if not f or f[0]['kind'] == 'ImplicitValueInitExpr': continue
            if strip(f[0])['kind'] != 'StringLiteral': continue
            nm = strip(f[0]).get('value')
            typ = strip(f[3])['referencedDecl']['name'].replace('AV_OPT_TYPE_', '')
            dv = f[4]; val = '0'
            if dv['kind'] == 'InitListExpr' and dv.get('inner'):
                e = self.E(dv['inner'][0]); val = self.csstring(e.s) if e.s is not None else e.c if not e.nul else 'null'
            unit = strip(f[8]).get('value', 'null') if len(f) > 8 else 'null'
            unit = unit if unit else 'null'
            setter = 'null'
            if typ != 'CONST':
                L = f[2]
                while L['kind'] != 'OffsetOfExpr' and L.get('inner'): L = L['inner'][0]
                R = L['R']; txt = self.tu.text(R[0])[R[2]:R[2] + 200]
                fld = re.match(r'\w+\s*\(([^)]*)\)', txt).group(1).split(',')[-1].strip()
                if txt.startswith('BSF_ELEMENT_OPTIONS_PIR'): fld = re.search(r',\s*(\w+),\s*\w+\)', txt).group(1)
                rec, ft = self.optrec(L, fld)
                if typ == 'IMAGE_SIZE': setter = f'static (o, v) => {{ var p = ({rec})o; (p.{fld}, p.{"h" if fld == "w" else "height"}) = (v.q.num, v.q.den); }}'
                elif ft[0] == 'int': setter = f'static (o, v) => (({rec})o).{fld} = ({csnum(ft)})v.i64'
                elif ft[0] == 'flt': setter = f'static (o, v) => (({rec})o).{fld} = ({csnum(ft)})v.dbl'
                elif typ == 'CHLAYOUT': setter = f'static (o, v) => SetLayout((({rec})o).{fld}, v.str)'
                elif ft[0] == 'rec': setter = f'static (o, v) => (({rec})o).{fld} = v.q'
                elif typ == 'COLOR': setter = f'static (o, v) => ParseColor((({rec})o).{fld}, v.str)'
                elif typ == 'BINARY': setter = f'static (o, v) => {{ var p = ({rec})o; p.{fld} = Hex(v.str); p.{fld}_len = (v.str?.Length ?? 0) / 2; }}'
                elif typ == 'DICT': setter = f'static (o, v) => (({rec})o).{fld} = ParseDict(v.str)'
                else: setter = f'static (o, v) => (({rec})o).{fld} = S(v.str)'
            if typ in ('STRING', 'BINARY', 'COLOR'): val = val if val.startswith('"') else 'null'
            elif val == 'null' or val == 'default': val = 'null' if typ == 'IMAGE_SIZE' else '0'
            rng = ''
            if typ not in ('CONST', 'STRING', 'BINARY', 'COLOR', 'CHLAYOUT', 'DICT', 'IMAGE_SIZE', 'PIXEL_FMT', 'SAMPLE_FMT'):
                lo, hi = (self.I(self.E(x)) for x in f[5:7]); rng = f' {{ Min = {lo.c}, Max = {hi.c} }}'
            out.append(f'            new({nm}, "{typ}", {val}, {unit}, {setter}){rng},')
        return ['options = [\n' + '\n'.join(out) + '\n        ]']

    def optrec(self, n, fld):
        if '.' in fld:
            first, *rest = fld.split('.')
            name, t = self.optrec(n, first)
            for f in rest: t = dict(self.tu.fieldlist(t[1]))[f]
            return name, t
        for name, d in self.tu.top.items():
            if name.startswith('struct ') and self.mainfile(d):
                for f, t in self.tu.fieldlist(name[7:]):
                    if f == fld and self.tu.top['struct ' + name[7:]].get('isctx', True) and name[7:] in self.m.ctxrecs: return name[7:], t
        for name, d in self.tu.top.items():
            if name.startswith('struct '):
                for f, t in self.tu.fieldlist(name[7:]):
                    if f == fld and name[7:] in self.m.ctxrecs: return name[7:], t
        raise NotImplementedError(f'option field {fld}')

    def mainfile(self, d): return d.get('L') and d['L'][0] == self.tu.main

    # ---- statements ----------------------------------------------------------------------------------------------------------------
    def comments(self, n, ind):
        L = n.get('R') or n.get('L')
        if not L or L[0] not in (self.tu.main,) or L[4] and False: return
        line = L[1]
        for l, txt in self.cm:
            if self.cpos < l < line:
                for s in txt.split('\n'): self.o(ind, s)
        self.cpos = max(self.cpos, line)

    def loadcomments(self):
        self.cm = []
        src = self.tu.src[self.tu.path]
        for m in re.finditer(r'^[ \t]*(/\*.*?\*/|//[^\n]*)[ \t]*$', src, re.M | re.S):
            line = src.count('\n', 0, m.start()) + 1 + m.group(0)[:len(m.group(0)) - len(m.group(0).lstrip())].count('\n')
            t = m.group(1)
            if t.startswith('/*'):
                ls = [re.sub(r'^\s*\*? ?', '', x).rstrip() for x in t[2:-2].lstrip('*!').split('\n')]
                ls = [x for x in ls if x]
                t = '\n'.join('// ' + x for x in ls)
            else: t = '// ' + t.lstrip('/ <')
            if re.search(r'[;{}]\s*$', t) and '=' in t: continue
            if t.strip('/ -=*\n'): self.cm.append((line, t))

    def o(self, ind, s): self.lines.append('    ' * ind + s if s else '')

    def S(self, n, ind):
        self.comments(n, ind)
        k = n['kind']
        f = getattr(self, 's_' + k, None)
        if f: return f(n, ind)
        self.expr(n, ind)

    def expr(self, n, ind):
        """Expression statement."""
        n = noparen(n)
        while n['kind'] == 'CStyleCastExpr' and n.get('castKind') == 'ToVoid': n = noparen(n['inner'][0])
        k = n['kind']
        if k == 'IntegerLiteral': return
        if k == 'BinaryOperator' and n['opcode'] == ',': self.expr(n['inner'][0], ind); self.expr(n['inner'][1], ind); return
        if k == 'BinaryOperator' and n['opcode'] in ('&&', '||'):
            c = self.cond(n['inner'][0])
            self.o(ind, f'if ({c.c})' if n['opcode'] == '&&' else f'if (!{c.par(90)})'); self.block(n['inner'][1], ind); return
        if k == 'ConditionalOperator':
            self.o(ind, f'if ({self.cond(n["inner"][0]).c})'); self.block(n['inner'][1], ind); self.o(ind, 'else'); self.block(n['inner'][2], ind); return
        if k == 'BinaryOperator' and n['opcode'] == '=':
            r = noparen(n['inner'][1])
            if r['kind'] == 'BinaryOperator' and r['opcode'] == '=' and self.T(r)[0] == 'rec':  # a = b = c on structs
                self.expr(r, ind)
        e = self.E(n)
        if not e.c: return
        u = strip(n)
        if u['kind'] in ('CallExpr',) or k in ('BinaryOperator', 'CompoundAssignOperator') and (k != 'BinaryOperator' or n['opcode'] == '=') or k == 'UnaryOperator' and n['opcode'] in ('++', '--'):
            if k in ('ImplicitCastExpr', 'CStyleCastExpr') and '(' in e.c: e = self.E(u)
            self.o(ind, e.c + ';')
        elif re.fullmatch(r'[\w@.]+', e.c) and k == 'DeclRefExpr': return
        else: self.o(ind, f'_ = {e.c};')

    def block(self, n, ind):
        """A statement in braces."""
        if n['kind'] == 'CompoundStmt': return self.s_CompoundStmt(n, ind)
        self.o(ind, '{'); self.S(n, ind + 1); self.o(ind, '}')

    def s_CompoundStmt(self, n, ind):
        self.o(ind, '{')
        self.scope.append({})
        for c in n.get('inner', []): self.S(c, ind + 1)
        self.scope.pop()
        if self.lines[-1].rstrip().endswith(':') and not self.lines[-1].lstrip().startswith('//'): self.lines[-1] += ' ;'
        self.o(ind, '}')

    def s_NullStmt(self, n, ind): pass
    def s_IfStmt(self, n, ind):
        i = n['inner']
        self.o(ind, f'if ({self.cond(i[0]).c})'); self.block(i[1], ind)
        if len(i) > 2:
            e = i[2]
            if e['kind'] == 'IfStmt':
                p = len(self.lines); self.s_IfStmt(e, ind); self.lines[p] = '    ' * ind + 'else ' + self.lines[p].lstrip()
            else: self.o(ind, 'else'); self.block(e, ind)

    def s_WhileStmt(self, n, ind): self.o(ind, f'while ({self.cond(n["inner"][0]).c})'); self.block(n['inner'][1], ind)
    def s_DoStmt(self, n, ind):
        b, c = n['inner']; cs = strip(c)
        jumps = []
        def j(x, p):
            if x['kind'] in ('BreakStmt', 'ContinueStmt'): jumps.append(x)
        walk(b, j)
        if cs['kind'] == 'IntegerLiteral' and cs['value'] == '0' and not jumps:
            if b['kind'] == 'CompoundStmt' and not any(x['kind'] == 'DeclStmt' for x in b.get('inner', [])):
                for x in b.get('inner', []): self.S(x, ind)
                return
            return self.block(b, ind)
        self.o(ind, 'do'); self.block(b, ind); self.lines[-1] += f' while ({self.cond(c).c});'

    def commas(self, n):
        n = noparen(n)
        if n['kind'] == 'CStyleCastExpr' and n.get('castKind') == 'ToVoid': n = noparen(n['inner'][0])
        if n['kind'] == 'BinaryOperator' and n['opcode'] == ',': return self.commas(n['inner'][0]) + self.commas(n['inner'][1])
        if n['kind'] == 'IntegerLiteral': return []
        e = self.E(n)
        return [e.c] if e.c and not re.fullmatch(r'[\w@.]+', e.c) else []

    def s_ForStmt(self, n, ind):
        init, _, cond, inc, b = [x if 'kind' in x else None for x in n['inner']]
        if b is None: b = {'kind': 'NullStmt'}
        wrapd = False
        ini = ''
        if init:
            if init['kind'] == 'DeclStmt':
                vs = init['inner']
                if len({self.vtype(v) for v in vs}) == 1 and all(self.T(v)[0] in ('int', 'ptr') and 'init' in v and ('v', self.tu.idx, v['id']) not in self.m.boxed for v in vs) and not self.hasgoto:
                    ty = self.vtype(vs[0])
                    ini = ty + ' ' + ', '.join(f'{self.declare(v)} = {self.vinit(v)}' for v in vs)
                else: wrapd = True; self.o(ind, '{'); ind += 1; self.S(init, ind)
            else: ini = ', '.join(self.commas(init))
        c = self.cond(cond).c if cond else ''
        self.o(ind, f'for ({ini}; {c}; {", ".join(self.commas(inc)) if inc else ""})'); self.block(b, ind)
        if wrapd: self.o(ind - 1, '}')

    def vinit(self, v): t = self.T(v); return self.coerce(self.E(v['inner'][-1]), t, self.m.reps.get(('v', self.tu.idx, v['id']))).c
    def vtype(self, v): return self.cs(self.T(v), self.m.reps.get(('v', self.tu.idx, v['id'])))

    def s_BreakStmt(self, n, ind): self.o(ind, 'break;')
    def s_ContinueStmt(self, n, ind): self.o(ind, 'continue;')
    def s_GotoStmt(self, n, ind): self.o(ind, f'goto {self.labels[n["targetLabelDeclId"]]};')
    def s_LabelStmt(self, n, ind):
        self.o(max(ind - 1, 0), f'{n["name"]}_:'); 
        if n.get('inner'):
            if n['inner'][0]['kind'] in ('NullStmt', 'DeclStmt'): self.lines[-1] += ' ;'
            self.S(n['inner'][0], ind)
        else: self.lines[-1] += ' ;'
    def s_ReturnStmt(self, n, ind):
        if not n.get('inner') : return self.o(ind, 'return;')
        t = self.T(n['inner'][0]); e = self.E(n['inner'][0])
        if self.rett == VOID: self.o(ind, e.c + ';'); return self.o(ind, 'return;')
        self.o(ind, f'return {self.coerce(e, self.rett, self.m.reps.get(("ret", self.fname))).c};')
    def s_GCCAsmStmt(self, n, ind): raise NotImplementedError('asm')
    def s_AttributedStmt(self, n, ind): self.S(n['inner'][-1], ind)

    # switch
    def ends(self, n):
        """Control never reaches the end of the statement."""
        k = n['kind']
        if k in ('BreakStmt', 'ReturnStmt', 'GotoStmt', 'ContinueStmt'): return True
        if k == 'CompoundStmt': return bool(n.get('inner')) and self.ends(n['inner'][-1])
        if k == 'IfStmt': return len(n['inner']) > 2 and self.ends(n['inner'][1]) and self.ends(n['inner'][2])
        if k in ('LabelStmt', 'CaseStmt', 'DefaultStmt', 'AttributedStmt'): return self.ends(n['inner'][-1])
        if k in ('WhileStmt', 'ForStmt'):
            c = n['inner'][0] if k == 'WhileStmt' else n['inner'][2]
            if c and not (strip(c)['kind'] == 'IntegerLiteral' and strip(c)['value'] != '0'): return False
            return not self.hasbreak(n['inner'][-1])
        if k == 'SwitchStmt':
            b = n['inner'][-1].get('inner', [])
            return bool(b) and any(self.isdefault(x) for x in b) and not self.hasbreak(n['inner'][-1]) and self.ends(b[-1])
        return False
    def isdefault(self, n):
        while n['kind'] in ('CaseStmt', 'DefaultStmt'):
            if n['kind'] == 'DefaultStmt': return True
            n = n['inner'][-1]
        return False
    def hasbreak(self, n):
        if n['kind'] == 'BreakStmt': return True
        if n['kind'] in ('WhileStmt', 'ForStmt', 'DoStmt', 'SwitchStmt'): return False
        return any(self.hasbreak(c) for c in n.get('inner', []) if isinstance(c, dict) and 'kind' in c)

    def s_SwitchStmt(self, n, ind):
        e = self.I(self.E(n['inner'][0])); t = self.T(n['inner'][0]); b = n['inner'][1]
        secs = []  # (labels, statements)
        items = b.get('inner', []) if b['kind'] == 'CompoundStmt' else [b]
        for c in items:
            labels = []
            while c['kind'] in ('CaseStmt', 'DefaultStmt'):
                if c['kind'] == 'DefaultStmt': labels.append('default')
                else:
                    v = self.casev(c['inner'][0], t)
                    if c.get('isGNURange'): v = f'>= {v} and <= {self.casev(c["inner"][1], t)}'
                    labels.append('case ' + v)
                first = c; c = c['inner'][-1]
            if labels:
                if secs and not secs[-1][1]: secs[-1][0].extend(labels); secs[-1][1].append(c)
                else: secs.append((labels, [c]))
            elif not secs: 
                if c['kind'] == 'DeclStmt': self.S(c, ind)
                else: self.m.warn.append(f'{self.fname}: statement before the first case')
            else: secs[-1][1].append(c)
        self.o(ind, f'switch ({e.c})'); self.o(ind, '{')
        for i, (labels, st) in enumerate(secs):
            st = [s for s in st if s['kind'] != 'NullStmt'] 
            for l in labels: self.o(ind + 1, l + ':')
            for s in st: self.S(s, ind + 2)
            if not (st and self.ends(st[-1])):
                if i + 1 == len(secs): self.o(ind + 2, 'break;')
                else:
                    g = secs[i + 1][0]; x = 'default' if 'default' in g else g[0]
                    self.o(ind + 2, f'goto {x};')
        self.o(ind, '}')

    def casev(self, n, t):
        e = self.E(n)
        if e.const is not None and (not e.sym or not fits(e.const, t) or t[0:2] != ('int', 32)): return e.c if e.lit and fits(e.const, t) and re.match('0[xX]', e.c) else lit(wrap(e.const, t), t)
        if e.sym and t == UINT: return f'(uint){e.par(90)}' if e.const is not None else e.c
        return e.c

    # declarations
    def declare(self, v):
        """Unique C# name of a local variable."""
        name = cid(v['name']); base = name; i = 2
        while name in self.used: name = f'{base}{i}'; i += 1
        self.used.add(name); self.locals[v['id']] = name
        return name

    def s_DeclStmt(self, n, ind):
        for v in n['inner']:
            if v['kind'] == 'VarDecl': self.local(v, ind)
            elif v['kind'] == 'RecordDecl' and v.get('completeDefinition'): self.tu.addrec(v)
            elif v['kind'] == 'EnumDecl':
                pass

    def local(self, v, ind):
        t = self.T(v); m = self.m; key = ('v', self.tu.idx, v['id']); rep = m.reps.get(key)
        ini = v['inner'][-1] if 'init' in v else None
        if ini is not None and strip(ini).get('referencedDecl', {}).get('id') == v['id']: ini = None
        if v.get('storageClass') == 'static':
            nm = f'{self.fname}_{v["name"]}'; self.locals[v['id']] = nm; self.globalvar(v, nm); return
        if v.get('storageClass') == 'extern': return
        name = self.declare(v)
        def top(s): self.pre.append('        ' + s) if self.hasgoto else self.o(ind, s)
        if t[0] == 'arr' or t[0] == 'rec' and t[1] not in VALUESTRUCTS or rep == 'box':
            isrec = t[0] == 'rec'
            ty = self.cs(('ptr', t), 'sptr') if rep == 'box' else self.cs(t)
            cnt = 1 if rep == 'box' else flat(t)[1] if not isrec else 0
            if t[0] == 'arr' and not cnt and 'VariableArrayType' or t[0] == 'arr' and '[' in v['type']['qualType'] and not re.search(r'\[\d+\]', v['type']['qualType']):
                m.warn.append(f'{self.fname}: variable length array {name}: {v["type"]["qualType"]}'); cnt = VLA
            new = f'new {ty}()' if isrec else f'{ty}.New{"Refs" if self.isrecptr(flat(t)[0]) and rep != "box" else ""}({cnt})'
            if self.recursive: self.o(ind, f'{ty} {name} = {new};') if not self.hasgoto else self.pre.append(f'        {ty} {name} = {new};')
            else:
                h = f'{self.fname}_{name.strip("@")}'; m.hoisted.append(f'private {ty} {h} = {new};')
                top(f'{ty} {name} = {h};')
            if ini is not None:
                if rep == 'box': self.o(ind, f'{name}.V = {self.coerce(self.E(ini), t).c};')
                elif isrec:
                    x = noparen(ini)
                    if x['kind'] == 'InitListExpr':
                        self.o(ind, f'{name}.Clear();')
                        for (f, ft), i in zip(self.initfields(t[1], x), x.get('inner', [])):
                            if i['kind'] == 'ImplicitValueInitExpr' or not f: continue
                            if ft[0] == 'arr' or ft[0] == 'rec' and ft[1] not in VALUESTRUCTS:
                                if strip(i)['kind'] == 'InitListExpr' and self.allzero(i): continue
                                self.o(ind, f'{name}.{cid(f)}.CopyFrom({self.initexpr(i, ft).c});')
                                continue
                            c = self.initval(i, ft, m.reps.get(('f', t[1], f)))
                            if c not in ('0', 'default', 'null', '0u', '0UL', '0L'): self.o(ind, f'{name}.{cid(f)}{".V" if m.reps.get(("f", t[1], f)) == "box" else ""} = {c};')
                    else: self.o(ind, f'{name}.CopyFrom({self.E(ini).c});')
                elif self.allzero(ini): self.o(ind, f'{name}.Clear{"Refs" if self.isrecptr(flat(t)[0]) else ""}({cnt});')
                else:
                    vals = []; self.flatvals(ini, t, vals); self.o(ind, f'{name}.Init([{", ".join(vals)}]);')
            return
        ty = self.cs(t, rep)
        if ini is not None and noparen(ini)['kind'] == 'InitListExpr' and t[0] != 'rec': ini = noparen(ini)['inner'][0]
        val = (self.initexpr(ini, t).c if t[0] == 'rec' else self.coerce(self.E(ini), t, rep).c) if ini is not None else None
        d = self.default(t, rep)
        if self.hasgoto:
            self.pre.append(f'        {ty} {name} = {d};')
            if val is not None: self.o(ind, f'{name} = {val};')
        else: self.o(ind, f'{ty} {name} = {val if val is not None else d};')

    def allzero(self, n):
        n = strip(n)
        if n['kind'] == 'ImplicitValueInitExpr': return True
        if n['kind'] == 'InitListExpr':
            it = n.get('array_filler', [None])[1:] if 'array_filler' in n else n.get('inner', [])
            return all(self.allzero(c) for c in it)
        return n['kind'] == 'IntegerLiteral' and n['value'] == '0'

    def changed(self, b, pid):
        """Is a member of the structure with this id assigned, or its address taken?"""
        r = []
        def base(x):
            x = noparen(x)
            while x['kind'] in ('MemberExpr', 'ArraySubscriptExpr', 'ImplicitCastExpr') and not x.get('isArrow') and x.get('castKind') != 'LValueToRValue': x = noparen(x['inner'][0])
            return x['kind'] == 'DeclRefExpr' and x['referencedDecl']['id'] == pid
        def g(x, p):
            k = x['kind']
            if (k == 'CompoundAssignOperator' or k == 'BinaryOperator' and x['opcode'] == '=' or k == 'UnaryOperator' and x['opcode'] in ('++', '--', '&')) and base(x['inner'][0]): r.append(x)
        walk(b, g); return bool(r)

    # ---- top level -------------------------------------------------------------------------------------------------------------------
    def function(self, n):
        name = self.fkey(n['name']); m = self.m; self.fname = name; self.fn = n
        if name in m.cfg.get('skip', ()): return
        ps = params(n); ft = self.tu.types.parse(n['type']['qualType']); self.rett = ft[1]
        self.locals = {}; self.used = set(); self.lines = []; self.scope = []; self.pre = []; self.labels = {}; self.apistr = False
        b = body(n); gotos = []
        def g(x, p):
            if x['kind'] == 'LabelStmt': self.labels[x['declId']] = x['name'] + '_'
            if x['kind'] == 'GotoStmt': gotos.append(x)
        walk(b, g)
        self.hasgoto = bool(gotos); self.recursive = name in m.recursive
        sig = []
        copies = []
        for i, p in enumerate(ps):
            t = self.T(p); r = m.reps.get(('p', name, i))
            if 'name' not in p: p['name'] = f'_{i}'
            nm = self.declare(p)
            if r == 'ref': sig.append(f'ref {self.cs(t[1], "obj")} {nm}')
            elif r == 'box':
                sig.append(f'{self.cs(t)} {nm}_'); ty = self.cs(('ptr', t), 'sptr'); h = f'{name}_{nm.strip("@")}'
                m.hoisted.append(f'private {ty} {h} = {box1(ty, t)};'); copies += [f'{ty} {nm} = {h};', f'{nm}.V = {nm}_;']
            elif t[0] == 'rec' and t[1] not in VALUESTRUCTS and self.changed(b, p['id']):
                # passed by value in C, a reference in C#
                ty = self.cs(t); sig.append(f'{ty} {nm}_'); h = f'{name}_{nm.strip("@")}'
                if self.recursive: copies.append(f'{ty} {nm} = new {ty}();')
                else: m.hoisted.append(f'private {ty} {h} = new {ty}();'); copies.append(f'{ty} {nm} = {h};')
                copies.append(f'{nm}.CopyFrom({nm}_);')
            else: sig.append(f'{self.cs(t, r)} {nm}')
        L = n['R'] or n['L']
        self.cpos = L[1]
        doc = []
        if self.mainfile(n):
            for l, txt in self.cm:
                k = l + txt.count('\n')
                if self.lastfn < l < L[1] and L[1] - k <= 3 and 'opyright' not in txt: doc = ['    /// <summary>' + (' '.join(x[3:] for x in txt.split('\n'))).replace('&', '&amp;').replace('<', '&lt;').replace('>', '&gt;') + '</summary>']
            self.lastfn = L[1]
        inline = n.get('inline') or any(c['kind'] == 'AlwaysInlineAttr' for c in n.get('inner', []))
        noinl = any(c['kind'] == 'NoInlineAttr' for c in n.get('inner', []))
        for c in b.get('inner', []): self.S(c, 2)
        if self.lines and re.search(r'^\s*\w+_:$', self.lines[-1]): self.lines[-1] += ' ;'
        out = doc + (['    [MethodImpl(MethodImplOptions.AggressiveInlining)]'] if inline else ['    [MethodImpl(MethodImplOptions.NoInlining)]'] if noinl else [])
        rt = self.cs(self.rett, m.reps.get(('ret', name)) if self.isrecptr(self.rett) else None)
        out += [f'    public {rt} {cid(name)}({", ".join(sig)})', '    {'] + ['        ' + c for c in copies] + self.pre + self.lines + ['    }', '']
        m.code[self.tu.idx] += out

    def record(self, n):
        name = n['name']; m = self.m; union = n.get('tagUsed') == 'union'
        if name in VALUESTRUCTS or name.split('_s')[0] in VALUESTRUCTS: return
        fs = self.tu.fieldlist(name)
        first = not union and fs and fs[0][1][0] == 'rec' and fs[0][1][1] not in VALUESTRUCTS and m.reps.get(('f', name, fs[0][0])) != 'box'
        out = [f'    public sealed class {name} : ICStruct<{name}>' + (', IFirst' if first else ''), '    {']; copy = []; clear = []; ctor = []
        if first: out.append(f'        public object First => {cid(fs[0][0])};')
        if union or any(c['kind'] == 'RecordDecl' and c.get('tagUsed') == 'union' and any(f['kind'] == 'FieldDecl' and not f.get('name') and self.T(f) == ('rec', c['name']) for f in n['inner']) for c in n.get('inner', [])):
            groups = [fs] if union else [self.tu.fieldlist(c['name']) for c in n['inner'] if c['kind'] == 'RecordDecl' and c.get('tagUsed') == 'union' and any(f['kind'] == 'FieldDecl' and not f.get('name') and self.T(f) == ('rec', c['name']) for f in n['inner'])]
            for g, uf in enumerate(groups):
                mem = '_mem' if g == 0 else f'_mem{g + 1}'
                if all(scalar(flat(t)[0]) for _, t in uf):
                    size = max(self.sizeof(t) for _, t in uf)
                    out.append(f'        private PU8 {mem} = PU8.New({size});'); copy.append(f'memcpy({mem}, o.{mem}, {size});'); clear.append(f'memset({mem}, 0, {size});')
                    for f, t in uf:
                        e = flat(t)[0]
                        if t[0] == 'arr': out.append(f'        public {pnum(e)} {cid(f)};'); ctor.append(f'{cid(f)} = {mem}' + ('' if pnum(e) == 'PU8' else f'.{pnum(e)[1:]}()') + ';')
                        elif pnum(t) == 'PU8': out.append(f'        public byte {cid(f)} {{ get => {mem}.V; set => {mem}.V = value; }}')
                        else: out.append(f'        public {csnum(t)} {cid(f)} {{ get => {mem}.{pnum(t)[1:]}().V; set {{ var p = {mem}.{pnum(t)[1:]}(); p.V = value; }} }}')
                    fs = [f for f in fs if f not in uf]
                elif all(t[0] == 'ptr' and (scalar(t[1]) or t[1] == VOID) for _, t in uf):
                    f0, t0 = uf[0]
                    for f, t in uf[1:]:
                        a, b = pnum(t0[1] if t0[1] != VOID else ('int', 8, False))[1:], pnum(t[1] if t[1] != VOID else ('int', 8, False))[1:]
                        out.append(f'        public {self.cs(t)} {cid(f)} {{ get => {cid(f0)}' + (f'.{b}()' if a != b else '') + f'; set => {cid(f0)} = value' + (f'.{a}()' if a != b else '') + '; }')
                    fs = [f for f in fs if f not in uf[1:]]
                else: m.warn.append(f'union {name} has members that are not numbers: they do not overlap')
        for f, t in fs:
            f2 = cid(f); rep = m.reps.get(('f', name, f)); e, cnt = flat(t)
            if rep == 'box':
                ty = self.cs(('ptr', t), 'sptr'); out.append(f'        public {ty} {f2} = {box1(ty, t)};'); copy.append(f'{f2}.V = o.{f2}.V;'); clear.append(f'{f2}.V = {self.default(t)};')
            elif t[0] == 'arr' and m.cfg.get('nullptrs') and e[0] == 'ptr' and self.isrecptr(e): # C starts with null pointers, not with objects
                ty = self.cs(t)
                out.append(f'        public {ty} {f2} = {ty}.NewRefs({cnt});')
                copy.append(f'Array.Copy(o.{f2}.A, o.{f2}.O, {f2}.A, {f2}.O, {cnt});'); clear.append(f'Array.Clear({f2}.A, {f2}.O, {cnt});')
            elif t[0] == 'arr':
                ty = self.cs(t)
                refs = 'Refs' if self.isrecptr(e) else ''  # an array of pointers starts with null pointers, one of structures has objects
                out.append(f'        public {ty} {f2} = {ty}.New{refs}({cnt});')
                copy.append(f'{f2}.CopyFrom{refs}(o.{f2});'); clear.append(f'{f2}.Clear{refs}({cnt});')
            elif t[0] == 'rec' and t[1] not in VALUESTRUCTS:
                out.append(f'        public {self.cs(t)} {f2} = new();'); copy.append(f'{f2}.CopyFrom(o.{f2});'); clear.append(f'{f2}.Clear();')
            else:
                r = 'object' if f in OBJFIELDS and t == ('ptr', VOID) else rep
                w = self.tu.bitfields(name).get(f)
                if w is not None and w < t[1]:
                    ty = self.cs(t, r); k = 32 if t[1] <= 32 else 64
                    out.append(f'        private {ty} _{f};'); out.append(f'        public {ty} {f2} {{ get => _{f}; set => _{f} = ' + (f'({ty})(value << {k - w} >> {k - w})' if t[2] else f'({ty})(value & {(1 << w) - 1}{"UL" if k == 64 else ""})') + '; }')
                else: out.append(f'        public {self.cs(t, r)} {f2};')
                copy.append(f'{f2} = o.{f2};'); clear.append(f'{f2} = {self.default(t, r)};')
        if ctor: out.append(f'        public {name}() {{ {" ".join(ctor)} }}')
        out += [f'        public void CopyFrom({name} o) {{ {" ".join(copy)} }}', f'        public void Clear() {{ {" ".join(clear)} }}', '    }', '']
        m.code[self.tu.idx] += out

    def globalvar(self, n, name):
        t = self.T(n); m = self.m; e, cnt = flat(t); self.locals = getattr(self, 'locals', {})
        if name in m.cfg.get('skip', ()): return
        old = getattr(self, 'fname', None)
        if not old: self.fname = name; self.used = set(); self.lines = []; self.apistr = False
        ini = n['inner'][-1] if 'init' in n else None; o = m.code[self.tu.idx]; const = 'const' in n['type']['qualType'].split('*')[-1] or 'const' in n['type']['qualType'] and t[0] == 'arr'
        fnref = []
        def fr(x, p):
            if x['kind'] == 'DeclRefExpr' and x['referencedDecl']['kind'] == 'FunctionDecl': fnref.append(x)
        if ini: walk(ini, fr)
        key = ('v', self.tu.idx, n['id'])
        if t[0] == 'rec' and t[1] in ('FFCodec', 'FFInputFormat', 'FFOutputFormat', 'AVInputFormat', 'AVCodecParser', 'FFCodecParser', 'FFBitStreamFilter', 'CodedBitstreamType'):
            c = self.initexpr(ini, t).c
            o.append(f'    /// <summary>A new instance of the module with its description.</summary>')
            o.append(f'    public static {t[1]} {name}() => new {m.cls}().{name}_();'); o.append(f'    private {t[1]} {name}_() => {c};'); o.append('')
            m.exports.append((t[1], name)); return
        if t[0] == 'rec' and t[1] == 'AVClass': return
        if t[0] == 'arr' and e[0] == 'rec' and e[1] == 'AVOption': return
        if t[0] == 'arr' and not cnt: cnt = self.arrlen(ini, t); 
        if t[0] == 'arr' and scalar(e) and const and ini is not None:
            v = []; self.flatvals(ini, t, v)
            ty = csnum(e); decl = f'static ReadOnlySpan<{ty}> {cid(name)} => [' if self.onlyindexed(name, n) else f'static readonly {pnum(e)} {cid(name)} = {pnum(e)}.Of(['
            if '=>' in decl: m.spans.add(cid(name))
            o.append('    public ' + decl); self.table(o, v); o.append('    ];' if '=>' in decl else '    ]);'); o.append(''); return
        refs = []
        if ini and const and not fnref: walk(ini, lambda x, p: refs.append(x) if x['kind'] == 'DeclRefExpr' and x['referencedDecl']['kind'] == 'VarDecl' else None)
        if refs and not (t[0] == 'rec' and t[1] in ('FFCodec',)):
            o = []; m.late.append((self.tu.idx, n['L'][1] if n.get('L') else 0, o))
        if t[0] == 'arr' or t[0] == 'rec' and t[1] not in VALUESTRUCTS:
            ty = self.cs(t)
            st = 'static readonly ' if const and not fnref else ''
            if ini is None: o.append(f'    public {ty} {cid(name)} = ' + (f'{ty}.New{"Refs" if self.isrecptr(flat(t)[0]) else ""}({cnt});' if t[0] == 'arr' else 'new();')); o.append(''); return
            if t[0] == 'arr': v = []; self.flatvals(ini, t, v); c = None
            else: c = self.initexpr(ini, t).c
            if fnref:
                o.append(f'    public {ty} {cid(name)};'); m.inits.append(f'{cid(name)} = ' + (c or f'{ty}.Of([{", ".join(v)}])') + ';')
            elif c: o.append(f'    public {st}{ty} {cid(name)} = {c};')
            else: o.append(f'    public {st}{ty} {cid(name)} = {ty}.Of(['); self.table(o, v, 1 if e[0] == 'rec' and e[1] not in VALUESTRUCTS else 0); o.append('    ]);')
            o.append(''); return
        rep = m.reps.get(key); ty = self.cs(t, rep)
        val = self.coerce(self.E(ini), t, rep).c if ini is not None else self.default(t, rep)
        if rep == 'box': ty = self.cs(('ptr', t), 'sptr'); val = f'{ty}.Of([{val}])'
        o.append(f'    public {"static readonly " if const and not fnref else ""}{ty} {cid(name)} = {val};'); o.append('')

    def arrlen(self, ini, t): return 0

    def table(self, o, v, per=0):
        line = '       '
        for x in v:
            if len(line) + len(x) > 140 or per and line.strip(): o.append(line); line = '       '
            line += ' ' + x + ','
        if line.strip(): o.append(line)

    def onlyindexed(self, name, n):
        ids = self.tu.pdecay
        return n['id'] not in ids and name not in self.m.cfg.get('ptrtables', ()) and not (n.get('storageClass') != 'static' and name in self.m.pnames)


def build(name, done):
    OBJFIELDS.clear(); OBJFIELDS.update(OBJFIELDS0)
    x = name
    while x: OBJFIELDS.update(MODULES[x].get('objfields', ())); x = MODULES[x].get('base', 'Dsp')
    cfg = MODULES[name]; m = Module(name, cfg, done); m.cls = cfg.get('cls', name)
    m.flows, m.boxes, m.boxif, m.refdep, m.refdep2, m.taken = [], set(), [], [], [], {}
    m.cand, m.candseen, m.allparams, m.fnames = set(), set(), set(), set(m.base.fnames) if m.base else set()
    m.dbase = m.base.dbase + len(m.base.delegates) if m.base else 0
    m.delcode, m.hoisted, m.exports, m.code, m.boxed = [], [], [], [], set()
    if m.base: m.allparams = set(m.base.allparams)
    tus = [TU(m, p, i) for i, p in enumerate(cfg['src'])]
    for a in cfg.get('patch', {}):
        if a not in m.patched: raise ValueError(f'nothing to patch: {a}')
    # names defined in several files
    seen = {}; m.rename = {}
    for tu in tus:
        for nm, d in tu.top.items():
            if nm.startswith('struct ') or not d.get('L') or d['L'][0] != tu.main and not d['L'][0].endswith('_template.c'): continue
            if nm in seen and seen[nm] != tu.idx and (d.get('storageClass') == 'static'): m.rename[(tu.idx, nm)] = f"{nm}_{os.path.basename(tu.path)[:-2]}"
            elif d['kind'] == 'VarDecl' or body(d): seen.setdefault(nm, tu.idx)
            if m.base and nm in m.base.emitted and d.get('storageClass') == 'static' and (d['kind'] == 'VarDecl' or body(d)): m.rename[(tu.idx, nm)] = f"{nm}_{os.path.basename(tu.path)[:-2]}"
    # static tables of headers: the same name in different headers is another table
    m.hfiles = dict(getattr(m.base, 'hfiles', {})) if m.base else {}
    for tu in tus:
        for nm, d in tu.top.items():
            if d['kind'] != 'VarDecl' or d.get('storageClass') != 'static' or not d.get('L') or (tu.idx, nm) in m.rename: continue
            f = tu.path if d['L'][0] == tu.main else d['L'][0]
            if f.startswith('/usr') or m.hfiles.setdefault(nm, f) == f: continue
            m.rename[(tu.idx, nm)] = f"{nm}_{re.sub(r'[^a-zA-Z0-9]', '_', os.path.basename(f)[:-2])}"
    if m.base:
        for tu in tus:
            for nm in tu.top:
                if nm.startswith('struct ') and nm[7:] in m.base.fields and tu.fieldlist(nm[7:]) and repr(tu.fieldlist(nm[7:])) != m.base.fields[nm[7:]]: m.emitted.discard(nm[7:]); m.known.discard(nm[7:])
    trs = [Tr(m, tu) for tu in tus]
    skip = set(cfg.get('skip', ()))
    # candidate functions: all functions with a body that CLib does not provide
    fdefs = []
    for tr in trs:
        tu = tr.tu; tu.pkey = {}; tu.pdecay = set(); tu.fdefs = []
        for nm, d in list(tu.top.items()):
            if d['kind'] != 'FunctionDecl' or not body(d): continue
            k = tr.fkey(nm)
            if k in m.known or (tr.tu.main != d['L'][0] and nm in CLIB): continue
            if d['L'][0].startswith('/usr'): continue
            if tr.tu.main != d['L'][0] and not d['L'][0].endswith('texturedsp_template.c'): d['hdr'] = True
            tu.fdefs.append(d)
    # only functions reachable from the main files
    for tr in trs:
        tu = tr.tu; byname = {d['name']: d for d in tu.fdefs}
        # also what an included .c file exports
        reach = [d for d in tu.fdefs if not d.get('hdr') or d['L'][0].endswith('.c') and d.get('storageClass') != 'static']; got = {d['name'] for d in reach}
        def v(x, p):
            if x['kind'] == 'DeclRefExpr' and x['referencedDecl']['kind'] == 'FunctionDecl':
                q = byname.get(x['referencedDecl']['name'])
                if q is not None and q['name'] not in got: got.add(q['name']); reach.append(q)
        for d in tu.top.values(): # codec descriptions that point to functions of an included .c file
            if d['kind'] == 'VarDecl' and d.get('L') and d['L'][0] == tu.main: walk(d, v)
        if cfg.get('objfields'): # functions of templates that are only used in tables
            for d in tu.fdefs:
                if d.get('storageClass') != 'static' and d['L'][0].endswith('_template.c') and d['name'] not in got: got.add(d['name']); reach.append(d)
        for d in reach: walk(d, v)
        tu.fdefs = reach
        for d in reach:
            k = tr.fkey(d['name']); m.fnames.add(k)
            for i, p in enumerate(params(d)):
                tu.pkey[p['id']] = ('p', k, i); t = tu.T(p); m.allparams.add(('p', k, i))
                if t == ('ptr', VOID) and (p.get('name') in OBJFIELDS or i == 1 and p.get('name') == 'arg' and 'AVCodecContext' in params(d)[0]['type']['qualType']): m.reps[('p', k, i)] = 'object'
                if t[0] == 'ptr' and not tr.isrecptr(t) and t[1][0] in ('int', 'flt', 'ptr', 'rec'): m.cand.add(('p', k, i))
    m.candseen = set(m.cand)
    for tr in trs:
        tu = tr.tu
        for d in tu.fdefs: tr.analyse(d)
        for nm, d in tu.top.items():
            if d['kind'] == 'VarDecl' and d.get('L') and d['L'][0] == tu.main: tr.analyse(d)
        # tables that are used as pointers
        def dec(n, p):
            if n['kind'] == 'DeclRefExpr' and n['referencedDecl']['kind'] == 'VarDecl':
                q = p
                if q is not None and q['kind'] == 'ImplicitCastExpr' and q.get('castKind') == 'ArrayToPointerDecay':
                    g = q.get('up'); c = q
                    while g is not None and g['kind'] == 'ArraySubscriptExpr' and g['inner'][0] is c and tr.T(g)[0] == 'arr':
                        c = g; g = g.get('up')
                        if g is not None and g['kind'] == 'ImplicitCastExpr' and g.get('castKind') == 'ArrayToPointerDecay': c = g; g = g.get('up')
                    if g is not None and g['kind'] == 'ArraySubscriptExpr' and g['inner'][0] is c:
                        a = g.get('up')
                        if not (a is not None and a['kind'] == 'UnaryOperator' and a['opcode'] == '&'): return
                elif q is not None and q['kind'] == 'UnaryExprOrTypeTraitExpr': return
                tu.pdecay.add(n['referencedDecl']['id'])
                m.pnames.add(n['referencedDecl']['name'])
        for d in tu.fdefs: walk(d, dec)
        if any(x.get('base', 'Dsp') == name for x in MODULES.values()):
            for nm, d in tu.top.items():
                if d['kind'] == 'VarDecl' and d.get('storageClass') != 'static': tu.pdecay.add(d['id'])
        for nm, d in tu.top.items():
            if d['kind'] == 'VarDecl' and 'init' in d: walk(d, dec)
    # function pointers of the same signature share the representation of their parameters
    for f, sigs in m.taken.items():
        for s in sigs:
            for i in range(12):
                m.flows.append((('sig', s, i), ('p', f, i))); m.flows.append((('p', f, i), ('sig', s, i)))
            if f not in m.callbacks if hasattr(m, 'callbacks') else True: pass
    for f, sigs in m.taken.items():
        for s in sigs:
            for i in range(12):
                if m.reps.get(('p', f, i)) == 'object': m.reps[('sig', s, i)] = 'object'
    for f, sigs in m.taken.items():
        for s in sigs:
            for i in range(12):
                if m.reps.get(('sig', s, i)) == 'object': m.reps[('p', f, i)] = 'object'
    callbacks = callback_names(tus, trs)
    for f in m.taken:
        for i in range(12):
            if f in callbacks:
                if ('p', f, i) in m.candseen: m.forced = getattr(m, 'forced', set()) | {('p', f, i)}
            else: m.cand.discard(('p', f, i))
    ch = True
    while ch:
        ch = False
        for a, b in m.refdep:
            if (a in m.cand) and b in m.allparams and b not in m.cand and not (m.base and m.base.reps.get(b) == 'ref'): m.cand.discard(a); ch = True
        for a, b in m.refdep2:
            if (a in m.cand) != (b in m.cand): m.cand.discard(a); m.cand.discard(b); ch = True
    m.cand |= {k for k in getattr(m, 'forced', set()) if k in FORCEREF(m, k, tus, trs) and not (cfg.get('root') == 'CLibParser' and k[2] == 4)}
    m.cand -= {k for k in m.cand if m.reps.get(k) == 'object'}
    for k in m.cand: m.reps[k] = 'ref'
    def unref(k):
        if m.reps.get(k) == 'ref': del m.reps[k]
    ch = True
    while ch:
        ch = False
        for key, bk in m.boxif:
            if key not in m.cand and bk and bk not in m.boxes: m.boxes.add(bk); ch = True
            if key in m.cand and bk in m.boxes and key not in getattr(m, 'forced', ()) and m.reps.get(bk) != 'ref' and bk not in m.cand:
                m.cand.discard(key); unref(key); ch = True
        for a, b in m.refdep:
            if a in m.cand and b in m.allparams and b not in m.cand and not (m.base and m.base.reps.get(b) == 'ref'): m.cand.discard(a); unref(a); ch = True
        for a, b in m.refdep2:
            if (a in m.cand) != (b in m.cand):
                for x in (a, b): m.cand.discard(x); unref(x)
                ch = True
    for k in m.boxes:
        if m.reps.get(k) not in ('ref',): m.reps[k] = 'box'; m.boxed.add(k)
    m.reps[('f', 'FFCodec', 'defaults')] = m.reps[('f', 'FFCodec', 'ch_layouts')] = 'sptr'
    for r in ('FFCodec_s311', 'FFCodec_s311_s319'): m.reps[('f', r, 'ch_layouts')] = 'sptr'
    for k in cfg.get('sptr', ()): m.reps[tuple(k)] = 'sptr'
    ch = True
    while ch:
        ch = False
        for a, b in m.flows:
            if m.reps.get(a) == 'sptr' and b not in m.reps: m.reps[b] = 'sptr'; ch = True
    # recursion
    calls = {}
    for tr in trs:
        for d in tr.tu.fdefs:
            s = calls.setdefault(tr.fkey(d['name']), set())
            walk(d, lambda x, p: s.add(tr.fkey(x['referencedDecl']['name'])) if x['kind'] == 'DeclRefExpr' and x['referencedDecl']['kind'] == 'FunctionDecl' else None)
    def reaches(a):
        seen, st = set(), list(calls.get(a, ()))
        while st:
            x = st.pop()
            if x == a: return True
            if x in seen: continue
            seen.add(x); st += calls.get(x, ())
        return False
    m.recursive = {f for f in calls if reaches(f)}
    m.ctxrecs = set(); m.trs = trs
    for tr in trs:
        def pd(n, p):
            if n['kind'] in ('ImplicitCastExpr', 'CStyleCastExpr') and n.get('castKind') == 'BitCast' and strip(n)['kind'] == 'MemberExpr' and strip(n).get('name') == 'priv_data':
                t = tr.T(n)
                if tr.isrecptr(t): m.ctxrecs.add(t[1][1])
        for d in tr.tu.fdefs: walk(d, pd)
    for tr in trs:
        m.code.append([]); tu = tr.tu; tr.loadcomments(); tr.lastfn = 0; tr.fname = None; tr.locals = {}
    for tr in trs:
        tu = tr.tu
        mains = [nm for nm, d in tu.top.items() if d.get('L') and (d['L'][0] == tu.main or d['L'][0].endswith('.c') and d['kind'] == 'FunctionDecl' and body(d) and d.get('storageClass') != 'static' or d['kind'] == 'VarDecl' and 'init' in d and not d.get('storageClass') and not d['L'][0].startswith('/usr'))]
        order = mains
        def emit(nm):
            d = tu.top[nm]
            if d['kind'] == 'FunctionDecl':
                if body(d): tr.function(d); tr.fname = None
            elif d['kind'] == 'VarDecl': tr.fname = None; tr.locals = {}; tr.globalvar(d, tr.fkey(nm)); tr.fname = None
            elif d['kind'] == 'RecordDecl': tr.record(d)
        def drain():
            while tr.need:
                nm = tr.need.pop(0)
                if nm.startswith('struct ') and nm not in tu.top: m.unresolved.add(nm); continue
                emit(nm)
        for nm in order:
            d = tu.top[nm]; k = nm.replace('struct ', '') if nm.startswith('struct ') else tr.fkey(nm)
            if nm.startswith('struct '): continue  # on demand
            if k in m.emitted: continue
            if d['kind'] == 'FunctionDecl' and not body(d): continue
            if d['kind'] == 'VarDecl' and 'init' not in d and d.get('storageClass') == 'extern': continue
            m.emitted.add(k); emit(nm); drain()
        drain()
    write(m, trs)
    for tu in tus:
        for nm in tu.top:
            if nm.startswith('struct ') and nm[7:] in m.emitted and nm[7:] not in CLIB and tu.fieldlist(nm[7:]): m.fields[nm[7:]] = repr(tu.fieldlist(nm[7:]))
    m.known = set(m.emitted)
    for k in list(m.reps):
        if k[0] in ('v',): del m.reps[k]
    m.unresolved -= m.emitted
    return m


def callback_names(tus, trs):
    """Functions named in FFCodec/FFInputFormat/... descriptions."""
    r = set()
    for tr in trs:
        for nm, d in tr.tu.top.items():
            if d['kind'] == 'VarDecl' and 'init' in d and tr.T(d)[0] == 'rec' and tr.T(d)[1] in APISTRUCTS:
                walk(d, lambda x, p: r.add(tr.fkey(x['referencedDecl']['name'])) if x['kind'] == 'DeclRefExpr' and x['referencedDecl']['kind'] == 'FunctionDecl' else None)
    return r

def FORCEREF(m, k, tus, trs): return {k}


def box1(ty, t):
    """A box for one variable; one that holds a pointer to a struct starts as null."""
    return f'{ty}.NewRefs(1)' if t[0] == 'ptr' and ty.startswith('SPtr<') else f'{ty}.New(1)'

HEAD = '''// Port of {src} (LGPL-2.1-or-later).
// Generated by tools/c2cs/c2cs.py from the C source; do not edit. Hand-written replacements go into a partial class (see `skip` in modules.py).
#pragma warning disable CS0162, CS0164, CS0168, CS0169, CS0219, CS0414, CS0649, CS1717, CS1718, CS8600, CS8601, CS8602, CS8603, CS8604, CS8618, CS8625, CS0652, CS1522, CS8981, CS0108, CS0472, CS0675
using System.Runtime.CompilerServices;
using SharpFF.Codec.CPort;

namespace {ns};
'''

# Modules whose code is in a package of its own; the package registers them by hand (AacPackage.cs, Ac3Package.cs).
PACKAGES = {'AacFixed': 'SharpFF.Codec.Aac', 'Ftr': 'SharpFF.Codec.Aac', 'Ac3Fixed': 'SharpFF.Codec.Ac3', 'Ac3EncFixed': 'SharpFF.Codec.Ac3'}


def write(m, trs):
    base = m.cfg.get('base', 'Dsp'); base = MODULES[base].get('cls', base) if base else m.cfg.get('root', 'CLib')
    fmt = m.cfg['src'][-1].startswith('libavformat')
    ns = 'SharpFF.Format.CPort' if fmt else 'SharpFF.Codec.CPort'
    out = f"{DN}/src/{'SharpFF.Format' if fmt else PACKAGES.get(m.name, 'SharpFF.Codec')}/CPort/{m.cfg.get('dir', 'Gen')}"; os.makedirs(out, exist_ok=True)
    for tr in trs:
        i = tr.tu.idx; src = tr.tu.path
        L = HEAD.format(src=src, ns=ns if not fmt else ns).split('\n')
        L.append(f'internal partial class {m.cls} : {base}' if i == 0 else f'internal partial class {m.cls}'); L.append('{')
        if i == 0:
            for c in consts(m): L.append('    ' + c)
            for c in m.delcode: L.append('    ' + c)
            for c in m.hoisted: L.append('    ' + c)
            if m.inits: L += ['', f'    public {m.cls}()', '    {'] + ['        ' + x for x in m.inits] + ['    }']
            L.append('')
        L += m.code[i]
        late = [o for _, _, o in sorted((x for x in m.late if x[0] == i), key=lambda x: x[1])]
        if late: # tables of pointers to other tables: a nested class, so that they are initialised after all others, whatever the order of the files
            lc = 'Late_' + re.sub(r'\W', '_', os.path.basename(src)[:-2]); body = [x for o in late for x in o]
            for x in body:
                if q := re.match(r'    public static readonly (\S+(?: \S+)*?) (@?\w+) = ', x): L.append(f'    public static {q[1]} {q[2]} => {lc}.{q[2]};')
            while body[-1] == '': body.pop()
            L += ['', f'    private static class {lc}', '    {'] + ['    ' + x if x else x for x in body] + ['    }', '']
        while L[-1] == '': L.pop()
        L.append('}')
        p = f"{out}/{os.path.basename(src)[:-2]}.g.cs"
        open(p, 'w').write('\n'.join(L) + '\n')


def registration():
    """The Register* methods, from the descriptions found in the generated files."""
    of = {(src.startswith('libavformat') or cfg.get('root') == 'CLibFormat' or cfg.get('base') == 'FmtBase', os.path.basename(src)[:-2]): (cfg.get('cls', name), cfg) for name, cfg in MODULES.items() for src in cfg['src']}
    for proj, hook0 in (('SharpFF.Codec', 'DesktopVideo'), ('SharpFF.Format', 'GameFormats')):
        d = f'{DN}/src/{proj}/CPort/Gen'; by = {}; bsfs = []
        if not os.path.isdir(d): continue
        for f in sorted(os.listdir(d)):
            cls, cfg = of.get((proj == 'SharpFF.Format', f[:-5]), (None, {}))
            if cls is None or cfg.get('noreg'): continue
            text = open(f'{d}/{f}').read()
            for ty, nm in re.findall(r'public static (\w+) (\w+)\(\) => new', text):
                if ty == 'FFBitStreamFilter': bsfs.append(f'        add({cls}.{nm});'); continue
                if nm in cfg.get('hide', ()): continue
                add = {'FFCodec': 'CEncoder' if nm.endswith('_encoder') else 'CDecoder', 'FFInputFormat': 'CDemuxer', 'FFOutputFormat': 'CMuxer', 'FFCodecParser': 'CParser'}.get(ty)
                file = ', true' if ty == 'FFInputFormat' and re.search(r'\bp\w*\.filename\b', text) else ''
                if add: by.setdefault(('Parse' if add == 'CParser' else 'Register') + cfg.get('hook', hook0), []).append(f'        {add}.Add({cls}.{nm}{file});')
        L = ['// <auto-generated> by tools/c2cs/c2cs.py </auto-generated>', f'using {proj}.CPort;', f'namespace {proj};', '', 'internal static partial class Registration', '{']
        for h, r in sorted(by.items()): L += [f'    static partial void {h}()', '    {'] + r + ['    }', '']
        if bsfs: L += ['    internal static void RegisterBitstreamFilters(Action<Func<FFBitStreamFilter>> add)', '    {'] + bsfs + ['    }', '']
        L[-1] = '}'
        open(f'{DN}/src/{proj}/CPort/Registration.g.cs', 'w').write('\n'.join(L) + '\n')


def consts(m):
    """Values of the enum constants, computed by the C compiler."""
    if not m.extconst: return []
    by = {}; inherited = {}; b = m.cfg.get('base', 'Dsp') if m.base else None
    while b:
        for p in MODULES[b]['src']:
            f = f"{DN}/src/{'SharpFF.Format' if p.startswith('libavformat') else PACKAGES.get(b, 'SharpFF.Codec')}/CPort/Gen/{os.path.basename(p)[:-2]}.g.cs"
            if os.path.exists(f): inherited.update(re.findall(r'public const \w+ (\w+) = (-?\d+);', open(f).read()))
        b = MODULES[b].get('base', 'Dsp' if b != 'Dsp' else None)
    for n, p in sorted(m.extconst): by.setdefault(p, []).append(n)
    r = []
    for idx, p in enumerate(m.cfg['src']):
        names = by.get(p)
        if not names: continue
        c = f'{TMP}/{m.name}_{idx}_k.c'
        src = open(f'{TMP}/{m.name}_{idx}.c', encoding='latin1').read()
        open(c, 'w', encoding='latin1').write(src + '\n' + '\n'.join(f'const long long k_v_{n} = (long long)({n});' for n in names) + '\n')
        q = subprocess.run(['clang', '-w', '-O0', '-D_GNU_SOURCE', '-DHAVE_AV_CONFIG_H', *LOG, f'-I{TMP}/{m.name}.d', '-I' + ROOT, '-I' + REF, f'-I{ROOT}/{os.path.dirname(p)}', '-I' + HERE, *near(m), *(['-DC2CS_FORMAT'] if p.startswith('libavformat') else []), *m.cfg.get('defs', []), '-include', 'prelude.h', '-S', '-emit-llvm', '-o', '-', c], capture_output=True, text=True, cwd=ROOT)
        if q.returncode: raise ValueError('constants: ' + q.stderr[:1500])
        vals = dict(re.findall(r'^@k_v_(\w+) = .*?constant i64 (-?\d+)', q.stdout, re.M))
        for n in names:
            if n not in vals: raise ValueError(f'no value for {n}')
            v = int(vals[n]); ty = 'int' if -2**31 <= v < 2**31 else 'uint' if 0 <= v < 2**32 else 'long'
            if n in m.base.emitted if m.base else False:
                if int(inherited.get(n, v)) == v: continue
                r.append(f'public new const {ty} {n} = {v};')
            else: r.append(f'public const {ty} {n} = {v};')
    return r


def clibsptr(k, i):
    sg = CLIBSIG.get(k, ())
    return i < len(sg) and any(x.startswith('SPtr<') for x in sg[i])


def manifest():
    """Names that the hand-written CLib provides."""
    s = set(); api = set(); sigs = {}
    for d in (f'{DN}/src/{p}/CPort' for p in ('SharpFF.Codec', *sorted(set(PACKAGES.values())), 'SharpFF.Format')):
        if not os.path.isdir(d): continue
        for f in os.listdir(d):
            if not f.endswith('.cs') or f in ('MpvCtx.cs', 'Mss2Wmv9.cs'): continue # their constants belong to other classes
            t = open(f'{d}/{f}').read()
            # not the types that hand-written parts of a module keep to themselves: C structures of other modules have the same names
            c = re.findall(r'^(?!\s*private\b)[^\n]*?\b(?:class|struct|delegate \w+) (\w+)', t, re.M); s |= set(c); api |= set(c)
            s |= set(re.findall(r'^\s*(?:\[[^\n]*\]\s*)?public (?:static |const |readonly )+[\w<>\[\]?.]+ @?(\w+)', t, re.M))
            for nm, ps in re.findall(r'^\s*(?:\[[^\n]*\]\s*)?public static [\w<>\[\]?.]+ @?(\w+)(?:<\w+>)?\(([^()]*)\)(?: where [^\n]*?)?(?: =>|\s*\{|\s*\n)', t, re.M):
                L = sigs.setdefault(nm, [])
                for i, x in enumerate(re.split(r',\s+(?![^<]*>)', ps) if ps else []):
                    while len(L) <= i: L.append(set())
                    L[i].add(x)
    s = {x for x in s if len(x) > 1 and x != 'CLib'}
    return s, api, sigs


VLA = 65536
VALPTR = {'bytestream2_init', 'avio_read', 'init_get_bits', 'init_get_bits8', 'ffio_read_size'}
# Names of hand-written parts of one class: (class, also for the classes derived from it)
OWNED = {'Node': ('Dsp', False), 'AV_EF_EXPLODE': ('Dsp', True), 'AVERROR_EOF': ('CLibBsf', True)}
TMP = os.environ.get('C2CS_TMP', '/tmp/c2cs'); os.makedirs(TMP, exist_ok=True)
CLIB, APISTRUCTS, CLIBSIG = manifest()

def base(n):
    """The names and representations of a base module, from the cache if possible."""
    cache = f'{TMP}/{n}.pickle'
    if os.path.exists(cache): return pickle.load(open(cache, 'rb'))
    run(n)
    return pickle.load(open(cache, 'rb'))


def run(n):
    b = MODULES[n].get('base', 'Dsp'); out = []
    try:
        m = build(n, {b: base(b)} if b else {})
        if any(x.get('base', 'Dsp') == n for x in MODULES.values()):
            keep = types.SimpleNamespace(**{k: getattr(m, k) for k in ('known', 'reps', 'funcs', 'fields', 'unions', 'fnames', 'delegates', 'dbase', 'allparams', 'emitted', 'exports', 'constbody', 'hfiles')}, warn=[], unresolved=[])
            pickle.dump(keep, open(f'{TMP}/{n}.pickle', 'wb'))
        out += [f'  {n}: {w}' for w in m.warn[:20]]
        if m.unresolved: out.append(f'  {n}: unresolved {" ".join(sorted(m.unresolved))}')
        out.append(f'ok {n} ' + ' '.join(f'{b}' for a, b in m.exports))
    except Exception as e:
        out.append(f'FAIL {n} {type(e).__name__} {e}')
        if os.environ.get('C2CS_TRACE'): raise
    return '\n'.join(out)


def main():
    names = sys.argv[1:] or list(MODULES)
    gc.disable()
    bases = {x.get('base', 'Dsp') for x in MODULES.values()}
    # Each module in a process of its own: a syntax tree takes up to 1 GB, and nothing is collected.
    with multiprocessing.Pool(1, maxtasksperchild=1) as p:
        for r in p.imap(run, [n for n in names if n in bases], 1): print(r, flush=True)
    rest = [n for n in names if n not in bases]
    if len(rest) < 2: rest = [print(run(n)) for n in rest]
    else:
        with multiprocessing.Pool(int(os.environ.get('C2CS_JOBS', 3)), maxtasksperchild=1) as p:
            for r in p.imap(run, rest, 1): print(r, flush=True)
    registration()


if __name__ == '__main__': main()
