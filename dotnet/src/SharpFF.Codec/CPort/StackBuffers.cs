using System.Runtime.CompilerServices;

namespace SharpFF.Codec.CPort;

// Buffers in local variables, for sizes that InlineArray2..16 do not cover. The JIT compiles a method that has both a stackalloc and a loop
// with full optimisation right away (on-stack replacement cannot move a stackalloc), so without the profile and the initialised static
// readonly fields that tier 1 code gets. Hot methods therefore use these instead of stackalloc.
[InlineArray(1)] internal struct Stack1<T> { private T _element; }
[InlineArray(25)] internal struct Stack25<T> { private T _element; }
[InlineArray(32)] internal struct Stack32<T> { private T _element; }
[InlineArray(48)] internal struct Stack48<T> { private T _element; }
[InlineArray(64)] internal struct Stack64<T> { private T _element; }
[InlineArray(128)] internal struct Stack128<T> { private T _element; }
[InlineArray(256)] internal struct Stack256<T> { private T _element; }
[InlineArray(63)] internal struct Stack63<T> { private T _element; }
