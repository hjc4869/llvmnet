; llvm.global_ctors entries that are undef or poison (BE-49, review 1.51), whose call would be undefined behavior, run
; nothing; the entries around them run in order. Native code calls such an entry. main returns 0.
@order = global i32 0

define internal void @first() {
  store i32 1, ptr @order
  ret void
}

define internal void @second() {
  %o = load i32, ptr @order
  %m = mul i32 %o, 10
  %n = add i32 %m, 2
  store i32 %n, ptr @order
  ret void
}

@llvm.global_ctors = appending global [4 x { i32, ptr, ptr }] [
  { i32, ptr, ptr } { i32 65535, ptr @first, ptr null },
  { i32, ptr, ptr } { i32 65535, ptr undef, ptr null },
  { i32, ptr, ptr } { i32 65535, ptr poison, ptr null },
  { i32, ptr, ptr } { i32 65535, ptr @second, ptr null }]

define i32 @main() {
  %o = load i32, ptr @order
  %ok = icmp eq i32 %o, 12
  %r = select i1 %ok, i32 0, i32 1
  ret i32 %r
}
