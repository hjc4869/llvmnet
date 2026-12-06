; load atomic and store atomic of float and double (BE-49, review 4.4), which Clang writes as integer atomics but
; LangRef allows (cmpxchg takes integers and pointers only). The values keep their bit patterns: -0.0 and a NaN payload.
; main returns 0.
@single = global float 1.5, align 4
@wide = global double 2.25, align 8

define i32 @main() {
  %a = load atomic float, ptr @single seq_cst, align 4
  %a_ok = fcmp oeq float %a, 1.5
  store atomic float -0.0, ptr @single release, align 4
  %b = load atomic float, ptr @single acquire, align 4
  %b_bits = bitcast float %b to i32
  %b_ok = icmp eq i32 %b_bits, -2147483648
  %d = load atomic double, ptr @wide monotonic, align 8
  %d_ok = fcmp oeq double %d, 2.25
  store atomic double 0x7FF8000000000001, ptr @wide seq_cst, align 8
  %e = load atomic double, ptr @wide seq_cst, align 8
  %e_bits = bitcast double %e to i64
  %e_ok = icmp eq i64 %e_bits, 9221120237041090561
  %r0 = and i1 %a_ok, %b_ok
  %r1 = and i1 %r0, %d_ok
  %r2 = and i1 %r1, %e_ok
  %r = select i1 %r2, i32 0, i32 1
  ret i32 %r
}
