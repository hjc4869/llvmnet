; Constrained floating point (-frounding-math, FENV_ACCESS) where the lowering's order matters (review 1.14, SA-14): an
; x86_fp80 ceil, which must become the C library's ceill during the link like a plain one, and an fmuladd in an FMA
; function, which must be fused like a plain one (0.1 * 10 - 1 is 2^-54 fused, 0 when rounded twice). main returns a
; mask of the checks that fail.
target triple = "x86_64-pc-linux-gnu"

declare x86_fp80 @llvm.experimental.constrained.ceil.f80(x86_fp80, metadata)
declare double @llvm.experimental.constrained.fmuladd.f64(double, double, double, metadata, metadata)

@x = global x86_fp80 0xK40009000000000000000
@a = global double 0x3FB999999999999A
@b = global double 10.0
@c = global double -1.0

define double @fused(double %a, double %b, double %c) #0 {
  %r = call double @llvm.experimental.constrained.fmuladd.f64(double %a, double %b, double %c, metadata !"round.dynamic", metadata !"fpexcept.strict") #1
  ret double %r
}

define i32 @main() #1 {
  %x = load volatile x86_fp80, ptr @x
  %ceil = call x86_fp80 @llvm.experimental.constrained.ceil.f80(x86_fp80 %x, metadata !"fpexcept.strict") #1
  %a = load volatile double, ptr @a
  %b = load volatile double, ptr @b
  %c = load volatile double, ptr @c
  %fused = call double @fused(double %a, double %b, double %c) #1
  %c0 = fcmp une x86_fp80 %ceil, 0xK4000C000000000000000
  %c1 = fcmp une double %fused, 0x3C90000000000000
  %m0 = zext i1 %c0 to i32
  %m1 = zext i1 %c1 to i32
  %s1 = shl i32 %m1, 1
  %mask = or i32 %m0, %s1
  ret i32 %mask
}

attributes #0 = { strictfp "target-features"="+fma" }
attributes #1 = { strictfp }
