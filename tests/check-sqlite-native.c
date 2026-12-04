#include <stdio.h>
#include <string.h>
#include "sqlite3.h"

extern int sqlite3_key(sqlite3 *, const void *, int);
extern int sqlite3_key_v2(sqlite3 *, const char *, const void *, int);
extern int sqlite3_rekey(sqlite3 *, const void *, int);
extern int sqlite3_rekey_v2(sqlite3 *, const char *, const void *, int);

int main(void) {
  sqlite3 *db = NULL;
  int ok = strcmp(sqlite3_libversion(), "3.53.4") == 0 &&
           sqlite3_open(":memory:", &db) == SQLITE_OK &&
           sqlite3_exec(db, "CREATE VIRTUAL TABLE docs USING fts5(text)", NULL, NULL, NULL) == SQLITE_OK &&
           sqlite3_key(db, "key", 3) == SQLITE_ERROR &&
           sqlite3_key_v2(db, "main", "key", 3) == SQLITE_ERROR &&
           sqlite3_rekey(db, "key", 3) == SQLITE_ERROR &&
           sqlite3_rekey_v2(db, "main", "key", 3) == SQLITE_ERROR;
  if (!ok) fprintf(stderr, "SQLite %s static provider check failed\n", sqlite3_libversion());
  sqlite3_close(db);
  return ok ? 0 : 1;
}
