// An exception that a dynamic exception specification does not allow reaches __cxa_call_unexpected, whose default
// std::unexpected handler calls std::terminate (review 1.67). Compiled as C++14, the last standard with throw(type).
#include <cstdlib>
#include <exception>

#ifdef __clang__
#pragma clang diagnostic ignored "-Wdynamic-exception-spec"
#pragma clang diagnostic ignored "-Wdeprecated-declarations"
#endif

static void handler()
{
    std::_Exit(73);
}

__attribute__((noinline)) static void only_int() throw(int)
{
    throw 1.5;
}

int main()
{
    std::set_terminate(handler);
    try {
        only_int();
    } catch (...) {
        return 4;
    }
    return 5;
}
