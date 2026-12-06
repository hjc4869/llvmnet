; Global initializers with vector constants bitcast to integers (BE-49, review 1.48): the scalar lowering reads such a
; vector from a constant in memory, which the initializer registers while it fills the globals and must allocate
; before it stores the constant's address. tests/ir.sh runs this with the default lowering and tests/vector-lowering.sh
; with --vector-lowering=scalar. main returns 0.
@word = global i32 bitcast (<4 x i8> <i8 1, i8 2, i8 3, i8 4> to i32)
@pair = global { i64, ptr } { i64 bitcast (<2 x i32> <i32 5, i32 6> to i64), ptr @word }
@half = global i16 bitcast (<2 x i8> <i8 7, i8 8> to i16)

define i32 @main() {
  %w = load i32, ptr @word
  %w_ok = icmp eq i32 %w, 67305985
  %l = load i64, ptr @pair
  %l_ok = icmp eq i64 %l, 25769803781
  %p = getelementptr { i64, ptr }, ptr @pair, i32 0, i32 1
  %q = load ptr, ptr %p
  %q_ok = icmp eq ptr %q, @word
  %h = load i16, ptr @half
  %h_ok = icmp eq i16 %h, 2055
  %a = and i1 %w_ok, %l_ok
  %b = and i1 %a, %q_ok
  %ok = and i1 %b, %h_ok
  %r = select i1 %ok, i32 0, i32 1
  ret i32 %r
}
