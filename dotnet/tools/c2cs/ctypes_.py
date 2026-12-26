"""C types as tuples, parsed from clang's type strings.
('int',bits,signed) ('flt',bits) ('void',) ('ptr',T) ('arr',T,n) ('rec',name) ('fn',ret,(params)) """
import re

VOID = ('void',)
INT, UINT, LONG, ULONG = ('int', 32, True), ('int', 32, False), ('int', 64, True), ('int', 64, False)
BASE = {
    'char': ('int', 8, True), 'signed char': ('int', 8, True), 'unsigned char': ('int', 8, False),
    'short': ('int', 16, True), 'unsigned short': ('int', 16, False), 'int': INT, 'unsigned int': UINT, 'unsigned': UINT,
    'long': LONG, 'unsigned long': ULONG, 'long long': LONG, 'unsigned long long': ULONG, '_Bool': INT, 'bool': INT,
    'cstr': ('cstr',), 'cfac': ('cfac',), # prelude.h
    'float': ('flt', 32), 'double': ('flt', 64), 'long double': ('flt', 64), 'void': VOID, '__builtin_va_list': VOID,
    'uint8_t': ('int', 8, False), 'int8_t': ('int', 8, True), 'uint16_t': ('int', 16, False), 'int16_t': ('int', 16, True),
    'uint32_t': UINT, 'int32_t': INT, 'uint64_t': ULONG, 'int64_t': LONG, 'size_t': ULONG, 'ptrdiff_t': LONG, 'intptr_t': LONG, 'uintptr_t': ULONG,
}
TOK = re.compile(r'\(unnamed (?:struct|union|enum) at [^)]*\)|\((?:unnamed|anonymous) at [^)]*\)|\(anonymous (?:struct|union|enum) at [^)]*\)|\w+(?:::)?|\.\.\.|[()*,\[\]]|::')
QUAL = {'const', 'volatile', 'restrict', '__restrict', '_Atomic', 'register', 'inline', '_Nonnull', '__attribute__'}


class Types:
    def __init__(self):
        self.typedefs = {}   # name -> type string or ('rec', name)
        self.anon = {}       # 'line:col' of an unnamed record -> generated name
        self.cache = {}

    def parse(self, s):
        t = self.cache.get(s)
        if t is None:
            toks = [x for x in TOK.findall(s) if x not in QUAL]
            t, rest = self._type(toks)
            if rest: raise ValueError(f'type "{s}": left {rest}')
            self.cache[s] = t
        return t

    def _type(self, toks):
        base, i = [], 0
        rec = None
        while i < len(toks):
            x = toks[i]
            if x in ('struct', 'union', 'enum'):
                kind, name = x, toks[i + 1]
                i += 2
                while name.endswith('::') and i < len(toks):  # struct A::(unnamed at ..) / struct A::B
                    name = toks[i]; i += 1
                if kind == 'enum': rec = INT
                elif name.startswith('('): rec = ('rec', self.anon.get(re.search(r':(\d+:\d+)\)', name).group(1), 'anon'))
                else: rec = ('rec', name)
            elif x.startswith('(') and len(x) > 1:
                rec = ('rec', self.anon.get(re.search(r':(\d+:\d+)\)', x).group(1), 'anon')); i += 1
            elif re.match(r'\w', x) and x != '...':
                if (base or rec): 
                    if ' '.join(base + [x]) in BASE or x in ('int', 'long', 'char', 'short'): base.append(x); i += 1; continue
                    break
                base.append(x); i += 1
            else: break
        if rec is None:
            n = ' '.join(b for b in base if b != 'signed' or len(base) == 1) if base != ['signed', 'char'] else 'signed char'
            n = {'short int': 'short', 'long int': 'long', 'long unsigned int': 'unsigned long', 'signed': 'int', 'unsigned short int': 'unsigned short', 'unsigned long int': 'unsigned long'}.get(n, n)
            if n in BASE: rec = BASE[n]
            elif n in self.typedefs:
                d = self.typedefs[n]
                rec = d if isinstance(d, tuple) else self.parse(d)
            else: rec = ('rec', n)
        return self._declarator(rec, toks[i:])

    def _declarator(self, t, toks):
        while toks and toks[0] == '*':
            t = ('ptr', t); toks = toks[1:]
        inner = None
        if len(toks) > 1 and toks[0] == '(' and toks[1] in ('*', '('):
            depth = 0
            for j, x in enumerate(toks):
                depth += (x == '(') - (x == ')')
                if depth == 0: break
            inner, toks = toks[1:j], toks[j + 1:]
        t, toks = self._suffix(t, toks)
        if inner is not None:
            t, rest = self._declarator(t, inner)
            if rest: raise ValueError(rest)
        return t, toks

    def _suffix(self, t, toks):
        if toks and toks[0] == '[':
            n, j = 0, 1
            if toks[1] != ']': n, j = int(toks[1]) if toks[1].isdigit() else 0, 2
            t, toks = self._suffix(t, toks[j + 1:])
            return ('arr', t, n), toks
        if toks and toks[0] == '(':
            args, toks = [], toks[1:]
            while toks[0] != ')':
                if toks[0] == ',': toks = toks[1:]; continue
                if toks[0] == '...': toks = toks[1:]; continue
                a, toks = self._type(toks)
                if a != VOID: args.append(a)
            return ('fn', t, tuple(args)), toks[1:]
        return t, toks


def flat(t):
    """Element type and element count of a (nested) array."""
    n = 1
    while t[0] == 'arr': n *= t[2]; t = t[1]
    return t, n
