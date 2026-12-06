; llvm.abs and the saturating additions and subtractions on <N x i1> (BE-49, review 1.45): as integers of one bit, true
; is -1, so abs is the identity, sadd.sat and uadd.sat are or, and ssub.sat and usub.sat are and-not. The typed lowering
; holds a mask's lanes as all ones or zero and must keep them so. main returns 0.
declare <4 x i1> @llvm.abs.v4i1(<4 x i1>, i1)
declare <4 x i1> @llvm.sadd.sat.v4i1(<4 x i1>, <4 x i1>)
declare <4 x i1> @llvm.uadd.sat.v4i1(<4 x i1>, <4 x i1>)
declare <4 x i1> @llvm.ssub.sat.v4i1(<4 x i1>, <4 x i1>)
declare <4 x i1> @llvm.usub.sat.v4i1(<4 x i1>, <4 x i1>)

@first = global <4 x i32> <i32 -1, i32 2, i32 -3, i32 4>
@second = global <4 x i32> <i32 -5, i32 -6, i32 7, i32 8>

define i32 @masks(i32 %operation) noinline {
entry:
  %a = load volatile <4 x i32>, ptr @first
  %b = load volatile <4 x i32>, ptr @second
  %m = icmp slt <4 x i32> %a, zeroinitializer
  %n = icmp slt <4 x i32> %b, zeroinitializer
  switch i32 %operation, label %abs [ i32 1, label %sadd
                                      i32 2, label %uadd
                                      i32 3, label %ssub
                                      i32 4, label %usub ]
abs:
  %r0 = call <4 x i1> @llvm.abs.v4i1(<4 x i1> %m, i1 false)
  br label %done
sadd:
  %r1 = call <4 x i1> @llvm.sadd.sat.v4i1(<4 x i1> %m, <4 x i1> %n)
  br label %done
uadd:
  %r2 = call <4 x i1> @llvm.uadd.sat.v4i1(<4 x i1> %m, <4 x i1> %n)
  br label %done
ssub:
  %r3 = call <4 x i1> @llvm.ssub.sat.v4i1(<4 x i1> %m, <4 x i1> %n)
  br label %done
usub:
  %r4 = call <4 x i1> @llvm.usub.sat.v4i1(<4 x i1> %m, <4 x i1> %n)
  br label %done
done:
  %r = phi <4 x i1> [ %r0, %abs ], [ %r1, %sadd ], [ %r2, %uadd ], [ %r3, %ssub ], [ %r4, %usub ]
  ; The mask selects between all-ones lanes and zero, so a lane that lost its sign bit shows.
  %lanes = select <4 x i1> %r, <4 x i32> <i32 1, i32 2, i32 4, i32 8>, <4 x i32> zeroinitializer
  %sum = call i32 @llvm.vector.reduce.or.v4i32(<4 x i32> %lanes)
  %bits = bitcast <4 x i1> %r to i4
  %wide = zext i4 %bits to i32
  %shifted = shl i32 %wide, 4
  %result = or i32 %sum, %shifted
  ret i32 %result
}
declare i32 @llvm.vector.reduce.or.v4i32(<4 x i32>)

define i32 @main() {
entry:
  %abs = call i32 @masks(i32 0)
  %abs_ok = icmp eq i32 %abs, 85
  %sadd = call i32 @masks(i32 1)
  %sadd_ok = icmp eq i32 %sadd, 119
  %uadd = call i32 @masks(i32 2)
  %uadd_ok = icmp eq i32 %uadd, 119
  %ssub = call i32 @masks(i32 3)
  %ssub_ok = icmp eq i32 %ssub, 68
  %usub = call i32 @masks(i32 4)
  %usub_ok = icmp eq i32 %usub, 68
  %a = and i1 %abs_ok, %sadd_ok
  %b = and i1 %a, %uadd_ok
  %c = and i1 %b, %ssub_ok
  %ok = and i1 %c, %usub_ok
  %result = select i1 %ok, i32 0, i32 1
  ret i32 %result
}
