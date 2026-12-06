; Vector GEPs with a constant index wider than 64 bits (review 1.12, SA-14): the index is truncated to the 64 bits of an
; address, as LLVM's GEP semantics say, so 2^64 + 1 bytes from each address is one byte. main returns 0 when both lanes
; and a struct field of a splatted index are where LLVM computes them.
target triple = "x86_64-pc-linux-gnu"

%pair = type { i32, [4 x i16] }
@bytes = global [8 x i8] zeroinitializer
@pairs = global [2 x %pair] zeroinitializer

define <2 x ptr> @wide(<2 x ptr> %p) noinline {
  %g = getelementptr i8, <2 x ptr> %p, i128 18446744073709551617
  ret <2 x ptr> %g
}

define <2 x ptr> @field(<2 x i64> %i) noinline {
  %g = getelementptr %pair, ptr @pairs, <2 x i64> %i, <2 x i32> <i32 1, i32 1>, <2 x i64> <i64 3, i64 3>
  ret <2 x ptr> %g
}

define i32 @main() {
  %v0 = insertelement <2 x ptr> poison, ptr @bytes, i64 0
  %v = insertelement <2 x ptr> %v0, ptr getelementptr (i8, ptr @bytes, i64 4), i64 1
  %w = call <2 x ptr> @wide(<2 x ptr> %v)
  %w0 = extractelement <2 x ptr> %w, i64 0
  %w1 = extractelement <2 x ptr> %w, i64 1
  %f = call <2 x ptr> @field(<2 x i64> <i64 0, i64 1>)
  %f0 = extractelement <2 x ptr> %f, i64 0
  %f1 = extractelement <2 x ptr> %f, i64 1
  %c0 = icmp ne ptr %w0, getelementptr (i8, ptr @bytes, i64 1)
  %c1 = icmp ne ptr %w1, getelementptr (i8, ptr @bytes, i64 5)
  %c2 = icmp ne ptr %f0, getelementptr (i8, ptr @pairs, i64 10)
  %c3 = icmp ne ptr %f1, getelementptr (i8, ptr @pairs, i64 22)
  %o1 = or i1 %c0, %c1
  %o2 = or i1 %o1, %c2
  %o3 = or i1 %o2, %c3
  %r = zext i1 %o3 to i32
  ret i32 %r
}
