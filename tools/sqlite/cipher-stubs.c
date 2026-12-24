/* SQLitePCLRaw's e_sqlite3 provider also imports SQLCipher's encryption entry points. Plain SQLite
   does not have them: with the shared library they are simply missing, but when SQLite is linked
   into the binary every import must resolve. These stubs fail the same way a missing feature would.
   Nothing in SmrutiBase calls them. */
#include "sqlite3.h"

int sqlite3_key(sqlite3 *db, const void *key, int len) { (void)db; (void)key; (void)len; return SQLITE_ERROR; }
int sqlite3_key_v2(sqlite3 *db, const char *name, const void *key, int len) { (void)db; (void)name; (void)key; (void)len; return SQLITE_ERROR; }
int sqlite3_rekey(sqlite3 *db, const void *key, int len) { (void)db; (void)key; (void)len; return SQLITE_ERROR; }
int sqlite3_rekey_v2(sqlite3 *db, const char *name, const void *key, int len) { (void)db; (void)name; (void)key; (void)len; return SQLITE_ERROR; }
