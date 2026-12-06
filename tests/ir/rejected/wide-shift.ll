; A shift of a vector reinterpreted as i256 by 2^64 bits, which the narrowing of wide vector integers leaves alone: a
; compile error about the i256, not a crash (review 1.13).
target triple = "x86_64-pc-linux-gnu"

@v = global <32 x i8> zeroinitializer

define i32 @main() {
  %x = load volatile <32 x i8>, ptr @v
  %b = bitcast <32 x i8> %x to i256
  %s = lshr i256 %b, 18446744073709551616
  %t = trunc i256 %s to i32
  ret i32 %t
}
