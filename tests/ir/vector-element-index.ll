; extractelement and insertelement at variable lane indices (BE-49, review 1.44): an index of i128, and indices out of
; range, whose result is poison but whose access must stay inside the vector, as native code clamps it. tests/ir.sh runs
; this with the default lowering and tests/vector-lowering.sh with --vector-lowering=scalar, where the accessors, optnone
; as Clang makes every function at -O0, keep their variable indices (the scalarizer skips optnone functions) and go
; through the vector's memory. main returns 0.
@sink = global i32 0

define <4 x i32> @insert(<4 x i32> %v, i32 %x, i64 %i) noinline optnone {
  %r = insertelement <4 x i32> %v, i32 %x, i64 %i
  ret <4 x i32> %r
}

define i32 @extract(<4 x i32> %v, i64 %i) noinline optnone {
  %r = extractelement <4 x i32> %v, i64 %i
  ret i32 %r
}

define <4 x i32> @insert128(<4 x i32> %v, i32 %x, i128 %i) noinline optnone {
  %r = insertelement <4 x i32> %v, i32 %x, i128 %i
  ret <4 x i32> %r
}

define i32 @extract128(<4 x i32> %v, i128 %i) noinline optnone {
  %r = extractelement <4 x i32> %v, i128 %i
  ret i32 %r
}

define <4 x i24> @insert24(<4 x i24> %v, i24 %x, i64 %i) noinline optnone {
  %r = insertelement <4 x i24> %v, i24 %x, i64 %i
  ret <4 x i24> %r
}

define i24 @extract24(<4 x i24> %v, i64 %i) noinline optnone {
  %r = extractelement <4 x i24> %v, i64 %i
  ret i24 %r
}

define void @keep(i32 %value) noinline optnone {
  %frozen = freeze i32 %value
  store volatile i32 %frozen, ptr @sink
  ret void
}

define i32 @main() {
entry:
  %v = insertelement <4 x i32> <i32 10, i32 20, i32 30, i32 40>, i32 0, i32 0
  %a = call <4 x i32> @insert(<4 x i32> %v, i32 9, i64 2)
  %a2 = call i32 @extract(<4 x i32> %a, i64 2)
  %a3 = call i32 @extract(<4 x i32> %a, i64 3)
  %a_ok2 = icmp eq i32 %a2, 9
  %a_ok3 = icmp eq i32 %a3, 40
  %b = call <4 x i32> @insert128(<4 x i32> %v, i32 7, i128 1)
  %b1 = call i32 @extract128(<4 x i32> %b, i128 1)
  %b3 = call i32 @extract128(<4 x i32> %b, i128 3)
  %b_ok1 = icmp eq i32 %b1, 7
  %b_ok3 = icmp eq i32 %b3, 40
  %w = insertelement <4 x i24> <i24 1, i24 2, i24 3, i24 4>, i24 0, i32 0
  %c = call <4 x i24> @insert24(<4 x i24> %w, i24 -5, i64 3)
  %c3 = call i24 @extract24(<4 x i24> %c, i64 3)
  %c1 = call i24 @extract24(<4 x i24> %c, i64 1)
  %c_ok3 = icmp eq i24 %c3, -5
  %c_ok1 = icmp eq i24 %c1, 2
  ; Out of range: poison results, kept only through freeze; the accesses must not touch other memory.
  %far = call <4 x i32> @insert(<4 x i32> %v, i32 1, i64 1099511627776)
  %below = call <4 x i32> @insert(<4 x i32> %far, i32 2, i64 -1)
  %far128 = call <4 x i32> @insert128(<4 x i32> %below, i32 3, i128 18446744073709551616)
  %far24 = call <4 x i24> @insert24(<4 x i24> %w, i24 4, i64 1099511627776)
  %e1 = call i32 @extract(<4 x i32> %far128, i64 1099511627776)
  %e2 = call i32 @extract128(<4 x i32> %far128, i128 -1)
  %e3 = call i24 @extract24(<4 x i24> %far24, i64 -1)
  %e3w = zext i24 %e3 to i32
  call void @keep(i32 %e1)
  call void @keep(i32 %e2)
  call void @keep(i32 %e3w)
  %ok0 = and i1 %a_ok2, %a_ok3
  %ok1 = and i1 %ok0, %b_ok1
  %ok2 = and i1 %ok1, %b_ok3
  %ok3 = and i1 %ok2, %c_ok3
  %ok = and i1 %ok3, %c_ok1
  %result = select i1 %ok, i32 0, i32 1
  ret i32 %result
}
