// Allocation failure in operator new (review 1.62): the new_handler runs until it uninstalls itself, sizes above
// SIZE_MAX / 2 fail instead of allocating, and the exceptions the C++ runtime throws are std::exception objects whose
// what() works, caught through their base classes.
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <exception>
#include <new>
#include <stdexcept>
#include <typeinfo>
#include <vector>

static int calls;

static void handler()
{
    if (++calls == 2)
        std::set_new_handler(nullptr);
}

struct Base {
    virtual ~Base() {}
};
struct Derived : Base {};

int main(int count, char **)
{
    volatile std::size_t huge = SIZE_MAX / 2 + count;
    std::set_new_handler(handler);
    try {
        void *pointer = ::operator new(huge);
        std::printf("allocated %d\n", pointer != nullptr);
    } catch (const std::bad_alloc &) {
        std::printf("bad_alloc after %d handler calls\n", calls);
    }
    calls = 0;
    std::set_new_handler(handler);
    try {
        void *pointer = ::operator new[](huge, std::align_val_t{64});
        std::printf("aligned allocated %d\n", pointer != nullptr);
    } catch (const std::bad_alloc &) {
        std::printf("aligned bad_alloc after %d handler calls\n", calls);
    }
    calls = 0;
    std::set_new_handler(handler);
    void *nothing = ::operator new(huge, std::nothrow);
    std::printf("nothrow null %d after %d handler calls\n", nothing == nullptr, calls);
    try {
        (void)::operator new(huge);
    } catch (const std::exception &error) {
        std::printf("as std::exception: %s (%s)\n", error.what(), typeid(error).name());
    }
    try {
        std::vector<int> values;
        values.reserve(huge);
    } catch (const std::logic_error &error) {
        // libstdc++ says "vector::reserve", libc++ "vector".
        std::printf("as std::logic_error: %d (%s)\n", std::strncmp(error.what(), "vector", 6) == 0, typeid(error).name());
    }
    Base base;
    Base &reference = base;
    try {
        (void)dynamic_cast<Derived &>(reference);
    } catch (const std::exception &error) {
        std::printf("as std::exception: %s (%s)\n", error.what(), typeid(error).name());
    }
    try {
        Base *null = nullptr;
        (void)typeid(*null).name();
    } catch (const std::exception &error) {
        std::printf("as std::exception: %s (%s)\n", error.what(), typeid(error).name());
    }
    return 0;
}
