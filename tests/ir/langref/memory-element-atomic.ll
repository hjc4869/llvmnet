; llvm.memmove over overlapping blocks in both directions, and the element.unordered.atomic forms of llvm.memcpy,
; llvm.memmove and llvm.memset, which llvmnet copies element by element, each element one access (BE-49, review 4.3).
; Native code calls __llvm_mem*_element_unordered_atomic_N for those, which only a managed runtime such as a JVM
; provides, so this has no native oracle. main returns 0.
declare void @llvm.memmove.p0.p0.i64(ptr, ptr, i64, i1)
declare void @llvm.memcpy.element.unordered.atomic.p0.p0.i64(ptr, ptr, i64, i32)
declare void @llvm.memmove.element.unordered.atomic.p0.p0.i64(ptr, ptr, i64, i32)
declare void @llvm.memset.element.unordered.atomic.p0.i64(ptr, i8, i64, i32)
@a = global [64 x i8] zeroinitializer, align 16
@b = global [16 x i32] [i32 1, i32 2, i32 3, i32 4, i32 5, i32 6, i32 7, i32 8, i32 9, i32 10, i32 11, i32 12, i32 13, i32 14, i32 15, i32 16], align 16
@c = global [16 x i32] zeroinitializer, align 16

define void @fill() noinline {
  br label %loop
loop:
  %i = phi i64 [ 0, %0 ], [ %n, %loop ]
  %p = getelementptr i8, ptr @a, i64 %i
  %v = trunc i64 %i to i8
  store i8 %v, ptr %p
  %n = add i64 %i, 1
  %d = icmp eq i64 %n, 64
  br i1 %d, label %exit, label %loop
exit:
  ret void
}

define i32 @main() {
  call void @fill()
  %up = getelementptr i8, ptr @a, i64 3
  call void @llvm.memmove.p0.p0.i64(ptr %up, ptr @a, i64 40, i1 false)
  %x = load i8, ptr getelementptr (i8, ptr @a, i64 42)
  %x_ok = icmp eq i8 %x, 39
  call void @fill()
  call void @llvm.memmove.p0.p0.i64(ptr @a, ptr %up, i64 40, i1 true)
  %y = load i8, ptr getelementptr (i8, ptr @a, i64 39)
  %y_ok = icmp eq i8 %y, 42
  call void @llvm.memcpy.element.unordered.atomic.p0.p0.i64(ptr align 4 @c, ptr align 4 @b, i64 64, i32 4)
  %c15 = load i32, ptr getelementptr (i32, ptr @c, i64 15)
  %c_ok = icmp eq i32 %c15, 16
  %b1 = getelementptr i32, ptr @b, i64 1
  call void @llvm.memmove.element.unordered.atomic.p0.p0.i64(ptr align 4 %b1, ptr align 4 @b, i64 60, i32 4)
  %b15 = load i32, ptr getelementptr (i32, ptr @b, i64 15)
  %m_ok = icmp eq i32 %b15, 15
  call void @llvm.memset.element.unordered.atomic.p0.i64(ptr align 4 @c, i8 7, i64 64, i32 4)
  %c3 = load i32, ptr getelementptr (i32, ptr @c, i64 3)
  %s_ok = icmp eq i32 %c3, 117901063
  %r0 = and i1 %x_ok, %y_ok
  %r1 = and i1 %r0, %c_ok
  %r2 = and i1 %r1, %m_ok
  %r3 = and i1 %r2, %s_ok
  %r = select i1 %r3, i32 0, i32 1
  ret i32 %r
}
