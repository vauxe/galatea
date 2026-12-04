#include "sqlite3.h"

/* Match the non-encrypting e_sqlite3 provider ABI. */
int sqlite3_key(sqlite3 *db, const void *key, int size) {
    (void)db; (void)key; (void)size;
    return SQLITE_ERROR;
}
int sqlite3_key_v2(sqlite3 *db, const char *name, const void *key, int size) {
    (void)name;
    return sqlite3_key(db, key, size);
}
int sqlite3_rekey(sqlite3 *db, const void *key, int size) {
    return sqlite3_key(db, key, size);
}
int sqlite3_rekey_v2(sqlite3 *db, const char *name, const void *key, int size) {
    return sqlite3_key_v2(db, name, key, size);
}
