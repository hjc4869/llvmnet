// Catch clause selection: catch (...) after a typed handler whose type has the program's first type id, and pointer
// handlers, which receive the thrown pointer's value and convert to qualified, void and base-class pointers; base
// classes that are ambiguous, private or protected; dynamic_cast across them.
#include <cstdio>

struct Base {
    virtual ~Base() {}
    int value = 7;
};
struct Other {
    int other = 3;
};
struct Derived : Other, Base {
    int extra = 9;
};
// Base is ambiguous in Ambiguous, reached once publicly and once through a private base (review 1.60).
struct Public : Base {};
struct Private : Base {};
struct Side {
    virtual ~Side() {}
};
struct Ambiguous : Public, private Private, Side {};
// A shared virtual base is one subobject, not an ambiguity, also for a null pointer (review 1.59).
struct Left : virtual Base {};
struct Right : virtual Base {};
struct Diamond : Left, Right {};
struct Hidden : protected Base {};

int main()
{
    try {
        throw 1.5;
    } catch (int) {
        std::puts("int handler");
        return 1;
    } catch (...) {
        std::puts("catch-all handler");
    }
    typedef char Array[4];
    Array text = {'H', 'i', '!', 0};
    try {
        throw text;
    } catch (Array &) {
        std::puts("array handler");
        return 1;
    } catch (const char *pointer) {
        std::printf("pointer handler: %s\n", pointer);
    }
    try {
        try {
            throw "literal";
        } catch (char *) {
            std::puts("dropped const");
            return 1;
        }
    } catch (const char *literal) {
        std::printf("kept const: %s\n", literal);
    }
    try {
        throw new Derived;
    } catch (void *any) {
        std::printf("void pointer: %d\n", any != nullptr);
        delete static_cast<Derived *>(any);
    }
    try {
        throw new Derived;
    } catch (Base *base) {
        std::printf("second base: %d\n", base->value);
        delete base;
    }
    try {
        throw static_cast<Derived *>(nullptr);
    } catch (Derived *null) {
        std::printf("null pointer: %d\n", null == nullptr);
    }
    // Review 1.59: null derived pointers, std::nullptr_t and multi-level qualification conversions.
    try {
        throw static_cast<Derived *>(nullptr);
    } catch (Base *null) {
        std::printf("null derived as base: %d\n", null == nullptr);
    } catch (...) {
        std::puts("null derived missed");
    }
    try {
        throw static_cast<Diamond *>(nullptr);
    } catch (Base *null) {
        std::printf("null diamond as virtual base: %d\n", null == nullptr);
    } catch (...) {
        std::puts("null diamond missed");
    }
    try {
        throw static_cast<Hidden *>(nullptr);
    } catch (Base *) {
        std::puts("null protected base caught (wrong)");
    } catch (...) {
        std::puts("null protected base rejected");
    }
    try {
        throw nullptr;
    } catch (int *null) {
        std::printf("nullptr as int pointer: %d\n", null == nullptr);
    }
    try {
        throw nullptr;
    } catch (const void *null) {
        std::printf("nullptr as void pointer: %d\n", null == nullptr);
    }
    int number = 5, *pointer = &number;
    try {
        throw &pointer;
    } catch (const int *const *qualified) {
        std::printf("added const at two levels: %d\n", **qualified);
    }
    try {
        throw &pointer;
    } catch (int *const *qualified) {
        std::printf("added const at the first level: %d\n", **qualified);
    }
    try {
        throw &pointer;
    } catch (const int **) {
        std::puts("added const below a non-const level (wrong)");
    } catch (...) {
        std::puts("unsafe qualification rejected");
    }
    // Review 1.60: ambiguity counts private bases; a shared virtual base is not ambiguous.
    try {
        throw Ambiguous();
    } catch (Base &) {
        std::puts("ambiguous base caught (wrong)");
    } catch (...) {
        std::puts("ambiguous base rejected");
    }
    try {
        throw Diamond();
    } catch (Base &base) {
        std::printf("virtual base: %d\n", base.value);
    }
    try {
        throw Hidden();
    } catch (Base &) {
        std::puts("protected base caught (wrong)");
    } catch (...) {
        std::puts("protected base rejected");
    }
    Ambiguous ambiguous;
    Side *side = &ambiguous;
    std::printf("dynamic_cast to an ambiguous base: %d\n", dynamic_cast<Base *>(side) != nullptr);
    std::printf("dynamic_cast to a private base: %d\n", dynamic_cast<Private *>(side) != nullptr);
    std::printf("dynamic_cast to a public base: %d\n", dynamic_cast<Public *>(side) == static_cast<Public *>(&ambiguous));
    Diamond diamond;
    Base *shared = static_cast<Left *>(&diamond);
    std::printf("dynamic_cast from a virtual base: %d %d\n", dynamic_cast<Right *>(shared) == static_cast<Right *>(&diamond),
                dynamic_cast<Diamond *>(shared) == &diamond);
    return 0;
}
