// A C++ exception that leaves a static constructor calls std::terminate, as no handler is above the constructors
// (BE-49, review 1.51): the handler, which an earlier constructor installs, exits with 73.
#include <cstdlib>
#include <exception>

static void handler()
{
    std::_Exit(73);
}

struct Install {
    Install() { std::set_terminate(handler); }
};

struct Thrower {
    Thrower() { throw 42; }
};

static Install install;
static Thrower thrower;

int main()
{
    return 1;
}
