; llvm.scmp and llvm.ucmp with results wider than 32 bits, and llvm.ldexp with exponents of every width and on
; x86_fp80 (BE-49, review 1.42 and 1.43): an exponent narrower than 32 bits is signed. A 64-bit one beyond int's range,
; which clang-22's x86 backend truncates, is in langref/ldexp-wide-exponent.ll. main returns 0.
declare i64 @llvm.scmp.i64.i32(i32, i32)
declare i40 @llvm.ucmp.i40.i32(i32, i32)
declare i8 @llvm.scmp.i8.i64(i64, i64)
declare double @llvm.ldexp.f64.i64(double, i64)
declare double @llvm.ldexp.f64.i16(double, i16)
declare float @llvm.ldexp.f32.i8(float, i8)
declare x86_fp80 @llvm.ldexp.f80.i32(x86_fp80, i32)
declare x86_fp80 @llvm.ldexp.f80.i16(x86_fp80, i16)

define i64 @scmp64(i32 %a, i32 %b) noinline {
  %r = call i64 @llvm.scmp.i64.i32(i32 %a, i32 %b)
  ret i64 %r
}

define i40 @ucmp40(i32 %a, i32 %b) noinline {
  %r = call i40 @llvm.ucmp.i40.i32(i32 %a, i32 %b)
  ret i40 %r
}

define i8 @scmp8(i64 %a, i64 %b) noinline {
  %r = call i8 @llvm.scmp.i8.i64(i64 %a, i64 %b)
  ret i8 %r
}

define double @ldexp64(double %x, i64 %e) noinline {
  %r = call double @llvm.ldexp.f64.i64(double %x, i64 %e)
  ret double %r
}

define double @ldexp16(double %x, i16 %e) noinline {
  %r = call double @llvm.ldexp.f64.i16(double %x, i16 %e)
  ret double %r
}

define float @ldexp8(float %x, i8 %e) noinline {
  %r = call float @llvm.ldexp.f32.i8(float %x, i8 %e)
  ret float %r
}

define x86_fp80 @ldexp80(x86_fp80 %x, i32 %e) noinline {
  %r = call x86_fp80 @llvm.ldexp.f80.i32(x86_fp80 %x, i32 %e)
  ret x86_fp80 %r
}

define x86_fp80 @ldexp80_16(x86_fp80 %x, i16 %e) noinline {
  %r = call x86_fp80 @llvm.ldexp.f80.i16(x86_fp80 %x, i16 %e)
  ret x86_fp80 %r
}

define i32 @main() {
entry:
  %s1 = call i64 @scmp64(i32 -5, i32 3)
  %s1_ok = icmp eq i64 %s1, -1
  %s2 = call i64 @scmp64(i32 7, i32 3)
  %s2_ok = icmp eq i64 %s2, 1
  %u1 = call i40 @ucmp40(i32 -5, i32 3)
  %u1_ok = icmp eq i40 %u1, 1
  %u2 = call i40 @ucmp40(i32 3, i32 -5)
  %u2_ok = icmp eq i40 %u2, -1
  %u3 = call i40 @ucmp40(i32 3, i32 3)
  %u3_ok = icmp eq i40 %u3, 0
  %n1 = call i8 @scmp8(i64 -1, i64 0)
  %n1_ok = icmp eq i8 %n1, -1
  %c0 = and i1 %s1_ok, %s2_ok
  %c1 = and i1 %c0, %u1_ok
  %c2 = and i1 %c1, %u2_ok
  %c3 = and i1 %c2, %u3_ok
  %compares = and i1 %c3, %n1_ok
  %compare_bit = select i1 %compares, i32 0, i32 1

  %l1 = call double @ldexp64(double 1.0, i64 1000)
  %l1_ok = fcmp oeq double %l1, 0x7E70000000000000
  %l2 = call double @ldexp64(double 1.0, i64 -1000)
  %l2_ok = fcmp oeq double %l2, 0x0170000000000000
  %l3 = call double @ldexp64(double 3.0, i64 -2)
  %l3_ok = fcmp oeq double %l3, 0.75
  %l4 = call double @ldexp16(double 1.0, i16 -1)
  %l4_ok = fcmp oeq double %l4, 0.5
  %l5 = call double @ldexp16(double 1.0, i16 1000)
  %l5_ok = fcmp oeq double %l5, 0x7E70000000000000
  %l6 = call float @ldexp8(float 8.0, i8 -3)
  %l6_ok = fcmp oeq float %l6, 1.0
  %d0 = and i1 %l1_ok, %l2_ok
  %d1 = and i1 %d0, %l3_ok
  %d2 = and i1 %d1, %l4_ok
  %d3 = and i1 %d2, %l5_ok
  %doubles = and i1 %d3, %l6_ok
  %double_bit = select i1 %doubles, i32 0, i32 2

  %x1 = call x86_fp80 @ldexp80(x86_fp80 0xK3FFFC000000000000000, i32 100)
  %x1_ok = fcmp oeq x86_fp80 %x1, 0xK4063C000000000000000
  %x2 = call x86_fp80 @ldexp80(x86_fp80 0xK3FFF8000000000000000, i32 -16400)
  %x2_ok = fcmp oeq x86_fp80 %x2, 0xK00000000200000000000
  %x3 = call x86_fp80 @ldexp80(x86_fp80 0xK3FFF8000000000000000, i32 20000)
  %x3_ok = fcmp oeq x86_fp80 %x3, 0xK7FFF8000000000000000
  %x4 = call x86_fp80 @ldexp80(x86_fp80 0xKBFFFC000000000000000, i32 -16445)
  %x4_ok = fcmp oeq x86_fp80 %x4, 0xK80000000000000000002
  %x5 = call x86_fp80 @ldexp80_16(x86_fp80 0xK3FFFC000000000000000, i16 -2)
  %x5_ok = fcmp oeq x86_fp80 %x5, 0xK3FFDC000000000000000
  %x6 = call x86_fp80 @ldexp80_16(x86_fp80 0xK3FFF8000000000000000, i16 -16446)
  %x6_ok = fcmp oeq x86_fp80 %x6, 0xK00000000000000000000
  %x8 = call x86_fp80 @ldexp80_16(x86_fp80 0xK3FFF8000000000000001, i16 -16446)
  %x8_ok = fcmp oeq x86_fp80 %x8, 0xK00000000000000000001
  %x7 = call x86_fp80 @ldexp80_16(x86_fp80 0xK3FFFC000000000000000, i16 -16446)
  %x7_ok = fcmp oeq x86_fp80 %x7, 0xK00000000000000000001
  %e0 = and i1 %x1_ok, %x2_ok
  %e1 = and i1 %e0, %x3_ok
  %e2 = and i1 %e1, %x4_ok
  %e3 = and i1 %e2, %x5_ok
  %e4 = and i1 %e3, %x6_ok
  %e5 = and i1 %e4, %x7_ok
  %extended = and i1 %e5, %x8_ok
  %extended_bit = select i1 %extended, i32 0, i32 4

  %r0 = or i32 %compare_bit, %double_bit
  %result = or i32 %r0, %extended_bit
  ret i32 %result
}
