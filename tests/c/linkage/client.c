int public_alias(int value);
int hidden_alias(int value);
int main(void) { return public_alias(14) == 42 && hidden_alias(34) == 42 ? 0 : 1; }
