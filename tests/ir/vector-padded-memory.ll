; Loads and stores of vectors whose store size is below their allocation size, <3 x float> and <3 x i32> (12 of 16
; bytes) and <3 x i24> (9 of 16), touch only the store size, as native code does (BE-49, review 1.47): the bytes after
; them keep their value. The optnone function keeps its vectors from the scalarizer, as Clang's -O0 does, the volatile
; accesses keep theirs in any function. tests/ir.sh runs this with the default lowering and tests/vector-lowering.sh
; with --vector-lowering=scalar. main returns 0.
@source = global [16 x i8] c"\01\02\03\04\05\06\07\08\09\0A\0B\0C\0D\0E\0F\10", align 16
@target = global [16 x i8] c"\AA\AA\AA\AA\AA\AA\AA\AA\AA\AA\AA\AA\AA\AA\AA\AA", align 16

define void @copy_float(ptr %dst, ptr %src) noinline optnone {
  %v = load <3 x float>, ptr %src, align 4
  store <3 x float> %v, ptr %dst, align 4
  ret void
}

define void @copy_volatile(ptr %dst, ptr %src) noinline {
  %v = load volatile <3 x i32>, ptr %src, align 4
  store volatile <3 x i32> %v, ptr %dst, align 4
  ret void
}

define void @copy_i24(ptr %dst, ptr %src) noinline {
  %v = load volatile <3 x i24>, ptr %src, align 4
  store volatile <3 x i24> %v, ptr %dst, align 4
  ret void
}

define i32 @check(i32 %size) noinline {
entry:
  br label %loop
loop:
  %i = phi i32 [ 0, %entry ], [ %next, %continue ]
  %bad = phi i32 [ 0, %entry ], [ %bad2, %continue ]
  %done = icmp eq i32 %i, 16
  br i1 %done, label %exit, label %body
body:
  %p = getelementptr i8, ptr @target, i32 %i
  %b = load i8, ptr %p
  %inside = icmp ult i32 %i, %size
  %i1 = add i32 %i, 1
  %t = trunc i32 %i1 to i8
  %expected = select i1 %inside, i8 %t, i8 -86
  %wrong = icmp ne i8 %b, %expected
  %w = zext i1 %wrong to i32
  %bad2 = or i32 %bad, %w
  store i8 -86, ptr %p
  br label %continue
continue:
  %next = add i32 %i, 1
  br label %loop
exit:
  ret i32 %bad
}

define i32 @main() {
  call void @copy_float(ptr @target, ptr @source)
  %a = call i32 @check(i32 12)
  call void @copy_volatile(ptr @target, ptr @source)
  %b = call i32 @check(i32 12)
  call void @copy_i24(ptr @target, ptr @source)
  %c = call i32 @check(i32 9)
  %b2 = shl i32 %b, 1
  %c2 = shl i32 %c, 2
  %r0 = or i32 %a, %b2
  %r = or i32 %r0, %c2
  ret i32 %r
}
