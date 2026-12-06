; Widening reductions (SV-21) whose leaves the reduction does not count the same number of times (review 1.1, SA-14).
; Two sums of absolute differences of 8 bytes each fill half of psadbw, so the backend may compute them with one
; instruction, the first leaf's lanes moved into the second's and the first replaced by zero; that is right only when the
; reduction counts both once. In @twice the first leaf is added twice, and in @paths each leaf reaches the reduction
; on one path only. main returns a mask of the results that differ from what the IR computes.
target triple = "x86_64-pc-linux-gnu"

declare i32 @llvm.vector.reduce.add.v8i32(<8 x i32>)
declare <8 x i32> @llvm.abs.v8i32(<8 x i32>, i1)

@a = global <8 x i8> <i8 20, i8 20, i8 20, i8 20, i8 20, i8 20, i8 20, i8 20>
@b = global <8 x i8> <i8 10, i8 10, i8 10, i8 10, i8 10, i8 10, i8 10, i8 10>
@c = global <8 x i8> <i8 1, i8 1, i8 1, i8 1, i8 1, i8 1, i8 1, i8 1>
@d = global <8 x i8> zeroinitializer
@base = global <8 x i32> <i32 1, i32 1, i32 1, i32 1, i32 1, i32 1, i32 1, i32 1>

; 2 * 80 + 8 = 168
define i32 @twice(<8 x i8> %a, <8 x i8> %b, <8 x i8> %c, <8 x i8> %d) noinline {
  %az = zext <8 x i8> %a to <8 x i32>
  %bz = zext <8 x i8> %b to <8 x i32>
  %ab = sub <8 x i32> %az, %bz
  %l1 = call <8 x i32> @llvm.abs.v8i32(<8 x i32> %ab, i1 false)
  %cz = zext <8 x i8> %c to <8 x i32>
  %dz = zext <8 x i8> %d to <8 x i32>
  %cd = sub <8 x i32> %cz, %dz
  %l2 = call <8 x i32> @llvm.abs.v8i32(<8 x i32> %cd, i1 false)
  %t1 = add <8 x i32> %l1, %l1
  %t2 = add <8 x i32> %t1, %l2
  %sum = call i32 @llvm.vector.reduce.add.v8i32(<8 x i32> %t2)
  ret i32 %sum
}

; 80 + 8 = 88 when %first, else 8 + 8 = 16
define i32 @paths(<8 x i8> %a, <8 x i8> %b, <8 x i8> %c, <8 x i8> %d, <8 x i32> %base, i1 %first) noinline {
entry:
  %az = zext <8 x i8> %a to <8 x i32>
  %bz = zext <8 x i8> %b to <8 x i32>
  %ab = sub <8 x i32> %az, %bz
  %l1 = call <8 x i32> @llvm.abs.v8i32(<8 x i32> %ab, i1 false)
  %cz = zext <8 x i8> %c to <8 x i32>
  %dz = zext <8 x i8> %d to <8 x i32>
  %cd = sub <8 x i32> %cz, %dz
  %l2 = call <8 x i32> @llvm.abs.v8i32(<8 x i32> %cd, i1 false)
  %x = add <8 x i32> %l1, %base
  %y = add <8 x i32> %l2, %base
  br i1 %first, label %one, label %other
one:
  br label %join
other:
  br label %join
join:
  %r = phi <8 x i32> [ %x, %one ], [ %y, %other ]
  %sum = call i32 @llvm.vector.reduce.add.v8i32(<8 x i32> %r)
  ret i32 %sum
}

define i32 @main() {
  %a = load volatile <8 x i8>, ptr @a
  %b = load volatile <8 x i8>, ptr @b
  %c = load volatile <8 x i8>, ptr @c
  %d = load volatile <8 x i8>, ptr @d
  %base = load volatile <8 x i32>, ptr @base
  %twice = call i32 @twice(<8 x i8> %a, <8 x i8> %b, <8 x i8> %c, <8 x i8> %d)
  %one = call i32 @paths(<8 x i8> %a, <8 x i8> %b, <8 x i8> %c, <8 x i8> %d, <8 x i32> %base, i1 true)
  %other = call i32 @paths(<8 x i8> %a, <8 x i8> %b, <8 x i8> %c, <8 x i8> %d, <8 x i32> %base, i1 false)
  %twice.ne = icmp ne i32 %twice, 168
  %one.ne = icmp ne i32 %one, 88
  %other.ne = icmp ne i32 %other, 16
  %m0 = zext i1 %twice.ne to i32
  %m1 = zext i1 %one.ne to i32
  %m2 = zext i1 %other.ne to i32
  %s1 = shl i32 %m1, 1
  %s2 = shl i32 %m2, 2
  %o1 = or i32 %m0, %s1
  %mask = or i32 %o1, %s2
  ret i32 %mask
}
