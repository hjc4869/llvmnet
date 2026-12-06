; A getelementptr of scalable vectors, which llvmnet does not translate: a compile error, not a crash (review 1.12).
target triple = "x86_64-pc-linux-gnu"

define <vscale x 4 x ptr> @addresses(ptr %p, <vscale x 4 x i64> %i) {
  %g = getelementptr i32, ptr %p, <vscale x 4 x i64> %i
  ret <vscale x 4 x ptr> %g
}

define i32 @main() {
  %g = call <vscale x 4 x ptr> @addresses(ptr null, <vscale x 4 x i64> zeroinitializer)
  ret i32 0
}
