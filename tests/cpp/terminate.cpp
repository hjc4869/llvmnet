#include <cstdlib>
#include <cstring>
#include <exception>

static void handler()
{
    std::_Exit(73);
}

static void returning_handler()
{
}

static void throwing_handler()
{
    throw 19;
}

static void throw_error()
{
    throw 42;
}

static void violate_noexcept() noexcept
{
    throw_error();
}

// A constructor that calls its own pure virtual function through a pointer reaches __cxa_pure_virtual.
struct Abstract {
    Abstract() { call(this); }
    virtual ~Abstract() {}
    virtual void run() = 0;
    static void call(Abstract *self) { self->run(); }
};
struct Concrete : Abstract {
    void run() override {}
};

// A function-local static whose initializer re-enters it: libstdc++ throws recursive_init_error, libc++abi aborts and
// system mode's guard calls std::terminate (review 1.56); none may initialize it twice.
static int recursive_static(int depth)
{
    static int value = depth < 2 ? recursive_static(depth + 1) + 1 : 0;
    return value;
}

int main(int count, char **arguments)
{
    if (count != 2)
        return 1;
    auto original = std::set_terminate(handler);
    if (!original || std::get_terminate() != handler)
        return 2;
    if (std::set_terminate(original) != handler || std::get_terminate() != original)
        return 3;
    if (std::strcmp(arguments[1], "default") == 0)
        original();
    std::set_terminate(handler);
    if (std::strcmp(arguments[1], "noexcept") == 0) {
        try {
            violate_noexcept();
        } catch (...) {
            return 4;
        }
    }
    if (std::strcmp(arguments[1], "return") == 0)
        std::set_terminate(returning_handler);
    if (std::strcmp(arguments[1], "throw") == 0)
        std::set_terminate(throwing_handler);
    if (std::strcmp(arguments[1], "uncaught") == 0)
        throw_error();
    if (std::strcmp(arguments[1], "pure") == 0)
        Concrete concrete;
    if (std::strcmp(arguments[1], "recursive") == 0)
        return recursive_static(0);
    // throw; with no exception being handled (review 1.58).
    if (std::strcmp(arguments[1], "rethrow") == 0)
        throw;
    std::terminate();
}