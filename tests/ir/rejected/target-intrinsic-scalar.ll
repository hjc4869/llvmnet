; A target intrinsic whose helper returns a vector, under --vector-lowering=scalar (BE-49, review 1.53): rejected with
; a diagnostic, as one taking a vector is. tests/vector-lowering.sh checks the message.
declare <16 x i8> @llvm.x86.sse3.ldu.dq(ptr)
@data = global [16 x i8] c"\01\02\03\04\05\06\07\08\09\0A\0B\0C\0D\0E\0F\10"

define i32 @main() {
  %v = call <16 x i8> @llvm.x86.sse3.ldu.dq(ptr @data)
  %e = extractelement <16 x i8> %v, i32 15
  %w = zext i8 %e to i32
  %ok = icmp eq i32 %w, 16
  %r = select i1 %ok, i32 0, i32 1
  ret i32 %r
}
