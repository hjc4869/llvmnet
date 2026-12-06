target datalayout = "e-p:64:64-i64:64-i128:128-n8:16:32:64-S128"
target triple = "x86_64-unknown-linux-gnu"
; A shift by the width or more is poison, which Clang -O2 speculates for `n < 128 ? x << n : 0` (review 1.55): the
; oversized shifts below run and their poison is selected away, so they must not trap.
@amount = global i32 128
@small = global i32 3
define i128 @safe_shl(i128 %value, i32 %count) noinline {
  %in_range = icmp ult i32 %count, 128
  %wide = zext i32 %count to i128
  %shifted = shl i128 %value, %wide
  %result = select i1 %in_range, i128 %shifted, i128 0
  ret i128 %result
}
define i128 @safe_lshr(i128 %value, i32 %count) noinline {
  %in_range = icmp ult i32 %count, 128
  %wide = zext i32 %count to i128
  %shifted = lshr i128 %value, %wide
  %result = select i1 %in_range, i128 %shifted, i128 0
  ret i128 %result
}
define i96 @safe_ashr96(i96 %value, i32 %count) noinline {
  %in_range = icmp ult i32 %count, 96
  %wide = zext i32 %count to i96
  %shifted = ashr i96 %value, %wide
  %sign = ashr i96 %value, 95
  %result = select i1 %in_range, i96 %shifted, i96 %sign
  ret i96 %result
}
define i32 @main() {
entry:
  %count = load volatile i32, ptr @amount
  %three = load volatile i32, ptr @small
  %a = call i128 @safe_shl(i128 1, i32 %count)
  %b = call i128 @safe_lshr(i128 -1, i32 %count)
  %c = call i96 @safe_ashr96(i96 -40, i32 %count)
  %d = call i128 @safe_shl(i128 1, i32 %three)
  %e = call i96 @safe_ashr96(i96 -40, i32 %three)
  %bad_a = icmp ne i128 %a, 0
  %bad_b = icmp ne i128 %b, 0
  %bad_c = icmp ne i96 %c, -1
  %bad_d = icmp ne i128 %d, 8
  %bad_e = icmp ne i96 %e, -5
  %ab = or i1 %bad_a, %bad_b
  %abc = or i1 %ab, %bad_c
  %abcd = or i1 %abc, %bad_d
  %failed = or i1 %abcd, %bad_e
  %result = zext i1 %failed to i32
  ret i32 %result
}
