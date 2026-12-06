; llvm.global_ctors entries that name aliases, and priorities above 65535 (BE-49, review 1.51): native code counts a
; priority as at most 65535 (AsmPrinter's getLimitedValue), so 2147483648 runs among the default's entries, in their
; order, after 101. main returns 0.
@order = global i32 0

define internal void @first() {
  %o = load i32, ptr @order
  %m = mul i32 %o, 10
  %n = add i32 %m, 1
  store i32 %n, ptr @order
  ret void
}

define internal void @second() {
  %o = load i32, ptr @order
  %m = mul i32 %o, 10
  %n = add i32 %m, 2
  store i32 %n, ptr @order
  ret void
}

define internal void @third() {
  %o = load i32, ptr @order
  %m = mul i32 %o, 10
  %n = add i32 %m, 3
  store i32 %n, ptr @order
  ret void
}

@second_alias = internal alias void (), ptr @second

@llvm.global_ctors = appending global [3 x { i32, ptr, ptr }] [
  { i32, ptr, ptr } { i32 2147483648, ptr @second_alias, ptr null },
  { i32, ptr, ptr } { i32 65535, ptr @first, ptr null },
  { i32, ptr, ptr } { i32 101, ptr @third, ptr null }]

define i32 @main() {
  %o = load i32, ptr @order
  %ok = icmp eq i32 %o, 321
  %r = select i1 %ok, i32 0, i32 1
  ret i32 %r
}
