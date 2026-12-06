; llvm.ldexp with a 64-bit exponent beyond int's range is the value times two to it (BE-49, review 1.43): infinity or
; zero. clang-22's x86 backend passes the exponent's low 32 bits to ldexp, so a native build returns the value itself
; for 2^32; tests/ir.sh runs this file through llvmnet only. main returns 0.
declare double @llvm.ldexp.f64.i64(double, i64)
declare float @llvm.ldexp.f32.i64(float, i64)

define double @ldexp64(double %x, i64 %e) noinline {
  %r = call double @llvm.ldexp.f64.i64(double %x, i64 %e)
  ret double %r
}

define float @ldexp32(float %x, i64 %e) noinline {
  %r = call float @llvm.ldexp.f32.i64(float %x, i64 %e)
  ret float %r
}

define i32 @main() {
entry:
  %a = call double @ldexp64(double 1.0, i64 4294967296)
  %a_ok = fcmp oeq double %a, 0x7FF0000000000000
  %b = call double @ldexp64(double -1.0, i64 -4294967296)
  %b_ok = fcmp oeq double %b, -0.0
  %c = call float @ldexp32(float 1.0, i64 9223372036854775807)
  %c_ok = fcmp oeq float %c, 0x7FF0000000000000
  %ab = and i1 %a_ok, %b_ok
  %ok = and i1 %ab, %c_ok
  %result = select i1 %ok, i32 0, i32 1
  ret i32 %result
}
