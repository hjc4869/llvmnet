; A landingpad's clauses are tried in their order (BE-49, review 1.41): a filter before catch (...), as an inlined
; function with a dynamic exception specification leaves it in its caller's try block, is violated before the catch
; (...) is tried, and the selector is negative; a catch before a filter matches first. main returns 0.
@_ZTIi = external constant ptr
@_ZTId = external constant ptr

declare i32 @__gxx_personality_v0(...)
declare ptr @__cxa_allocate_exception(i64)
declare void @__cxa_throw(ptr, ptr, ptr)
declare ptr @__cxa_begin_catch(ptr)
declare void @__cxa_end_catch()
declare i32 @llvm.eh.typeid.for.p0(ptr)

define void @throw_double() {
entry:
  %exception = call ptr @__cxa_allocate_exception(i64 8)
  store double 1.5, ptr %exception, align 8
  call void @__cxa_throw(ptr %exception, ptr @_ZTId, ptr null)
  unreachable
}

; throw(int) around a double, then catch (...): the filter is violated.
define i32 @filter_first() personality ptr @__gxx_personality_v0 {
entry:
  invoke void @throw_double() to label %normal unwind label %pad
normal:
  ret i32 1
pad:
  %landing = landingpad { ptr, i32 } filter [1 x ptr] [ptr @_ZTIi] catch ptr null
  %handle = extractvalue { ptr, i32 } %landing, 0
  %selector = extractvalue { ptr, i32 } %landing, 1
  %object = call ptr @__cxa_begin_catch(ptr %handle)
  call void @__cxa_end_catch()
  %violated = icmp slt i32 %selector, 0
  %result = select i1 %violated, i32 0, i32 2
  ret i32 %result
}

; throw() then catch (...): the empty filter is violated.
define i32 @empty_filter_first() personality ptr @__gxx_personality_v0 {
entry:
  invoke void @throw_double() to label %normal unwind label %pad
normal:
  ret i32 4
pad:
  %landing = landingpad { ptr, i32 } filter [0 x ptr] zeroinitializer catch ptr null
  %handle = extractvalue { ptr, i32 } %landing, 0
  %selector = extractvalue { ptr, i32 } %landing, 1
  %object = call ptr @__cxa_begin_catch(ptr %handle)
  call void @__cxa_end_catch()
  %violated = icmp slt i32 %selector, 0
  %result = select i1 %violated, i32 0, i32 8
  ret i32 %result
}

; catch (double) before throw(): the catch matches first.
define i32 @catch_first() personality ptr @__gxx_personality_v0 {
entry:
  invoke void @throw_double() to label %normal unwind label %pad
normal:
  ret i32 16
pad:
  %landing = landingpad { ptr, i32 } catch ptr @_ZTId filter [0 x ptr] zeroinitializer
  %handle = extractvalue { ptr, i32 } %landing, 0
  %selector = extractvalue { ptr, i32 } %landing, 1
  %object = call ptr @__cxa_begin_catch(ptr %handle)
  %value = load double, ptr %object, align 8
  call void @__cxa_end_catch()
  %expected = call i32 @llvm.eh.typeid.for.p0(ptr @_ZTId)
  %matched = icmp eq i32 %selector, %expected
  %value_ok = fcmp oeq double %value, 1.5
  %ok = and i1 %matched, %value_ok
  %result = select i1 %ok, i32 0, i32 32
  ret i32 %result
}

; catch (int), throw(double), catch (double): the int catch does not match, the filter allows the double, and the
; double catch after it matches.
define i32 @catch_after_filter() personality ptr @__gxx_personality_v0 {
entry:
  invoke void @throw_double() to label %normal unwind label %pad
normal:
  ret i32 64
pad:
  %landing = landingpad { ptr, i32 } catch ptr @_ZTIi filter [1 x ptr] [ptr @_ZTId] catch ptr @_ZTId
  %handle = extractvalue { ptr, i32 } %landing, 0
  %selector = extractvalue { ptr, i32 } %landing, 1
  %object = call ptr @__cxa_begin_catch(ptr %handle)
  %value = load double, ptr %object, align 8
  call void @__cxa_end_catch()
  %expected = call i32 @llvm.eh.typeid.for.p0(ptr @_ZTId)
  %matched = icmp eq i32 %selector, %expected
  %value_ok = fcmp oeq double %value, 1.5
  %ok = and i1 %matched, %value_ok
  %result = select i1 %ok, i32 0, i32 128
  ret i32 %result
}

define i32 @main() {
entry:
  %first = call i32 @filter_first()
  %second = call i32 @empty_filter_first()
  %third = call i32 @catch_first()
  %fourth = call i32 @catch_after_filter()
  %a = or i32 %first, %second
  %b = or i32 %a, %third
  %result = or i32 %b, %fourth
  ret i32 %result
}
