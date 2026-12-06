; Global initializers that are constant expressions of vector type (review 1.6, SA-14): an address reinterpreted as a
; vector has no elements to read at compile time, so the initializer computes and stores it whole. Beside them, arrays
; and vectors of constant data, which are copied from LLVM's bytes (review 5.1), alone and inside a structure.
; main returns a mask of the checks that fail.
target triple = "x86_64-pc-linux-gnu"

@a = global i32 1
@b = global [2 x i64] [i64 3, i64 4]
@v = global <2 x i32> bitcast (i64 ptrtoint (ptr @a to i64) to <2 x i32>)
@n = global <8 x i8> bitcast (i64 ptrtoint (ptr getelementptr (i8, ptr @b, i64 8) to i64) to <8 x i8>)
@q = global <16 x i4> bitcast (i64 ptrtoint (ptr @a to i64) to <16 x i4>)
@s = global { i8, <2 x i32>, [3 x i16], [2 x double] } { i8 7, <2 x i32> bitcast (i64 ptrtoint (ptr @a to i64) to <2 x i32>), [3 x i16] [i16 -1, i16 2, i16 300], [2 x double] [double 1.5, double -2.25] }
@h = global [5 x half] [half 1.0, half 2.0, half 0xH3C00, half 0xH0000, half 0xHFC00]

define i32 @main() {
  %a = ptrtoint ptr @a to i64
  %b8 = ptrtoint ptr getelementptr (i8, ptr @b, i64 8) to i64
  %v = load volatile i64, ptr @v
  %n = load volatile i64, ptr @n
  %q = load volatile i64, ptr @q
  %sv = load volatile i64, ptr getelementptr (i8, ptr @s, i64 8)
  %s16 = load volatile i16, ptr getelementptr (i8, ptr @s, i64 20)
  %s16c = load volatile i16, ptr getelementptr (i8, ptr @s, i64 18)
  %sd = load volatile double, ptr getelementptr (i8, ptr @s, i64 32)
  %h4 = load volatile i16, ptr getelementptr (i8, ptr @h, i64 8)
  %h1 = load volatile i16, ptr getelementptr (i8, ptr @h, i64 2)
  %c0 = icmp ne i64 %v, %a
  %c1 = icmp ne i64 %n, %b8
  %c2 = icmp ne i64 %q, %a
  %c3 = icmp ne i64 %sv, %a
  %c4 = icmp ne i16 %s16, 300
  %c5 = icmp ne i16 %s16c, 2
  %c6 = fcmp une double %sd, -2.25
  %c7 = icmp ne i16 %h4, -1024
  %c8 = icmp ne i16 %h1, 16384
  %m0 = zext i1 %c0 to i32
  %m1 = zext i1 %c1 to i32
  %m2 = zext i1 %c2 to i32
  %m3 = zext i1 %c3 to i32
  %m4 = zext i1 %c4 to i32
  %m5 = zext i1 %c5 to i32
  %m6 = zext i1 %c6 to i32
  %m7 = zext i1 %c7 to i32
  %m8 = zext i1 %c8 to i32
  %s1 = shl i32 %m1, 1
  %s2 = shl i32 %m2, 2
  %s3 = shl i32 %m3, 3
  %s4 = shl i32 %m4, 4
  %s5 = shl i32 %m5, 5
  %s6 = shl i32 %m6, 6
  %s7 = shl i32 %m7, 7
  %s8 = shl i32 %m8, 8
  %o1 = or i32 %m0, %s1
  %o2 = or i32 %o1, %s2
  %o3 = or i32 %o2, %s3
  %o4 = or i32 %o3, %s4
  %o5 = or i32 %o4, %s5
  %o6 = or i32 %o5, %s6
  %o7 = or i32 %o6, %s7
  %mask = or i32 %o7, %s8
  ret i32 %mask
}
