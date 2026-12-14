import type { Page } from "@playwright/test";

export const recoveryDatabaseName = "claimgrind.operation-recovery.1";

/** Inspect committed native state independently of the application adapter. */
export const recoveryRecords = (
  page: Page,
  { allowMissing = false }: { allowMissing?: boolean } = {},
): Promise<Record<string, unknown>[]> =>
  page.evaluate(
    ({ missingIsEmpty, databaseName }) =>
      new Promise<Record<string, unknown>[]>((resolve, reject) => {
        const request = indexedDB.open(databaseName);
        request.onupgradeneeded = () => {
          request.transaction?.abort();
          if (missingIsEmpty) {
            resolve([]);
          } else {
            reject(new Error("Expected an existing committed recovery database"));
          }
        };
        request.onerror = () => {
          reject(new Error("Recovery inspection could not open storage"));
        };
        request.onsuccess = () => {
          const database = request.result;
          const tx = database.transaction("attempts", "readonly");
          let records: Record<string, unknown>[] = [];
          const read = tx.objectStore("attempts").getAll();
          read.onsuccess = () => {
            records = read.result as Record<string, unknown>[];
          };
          tx.oncomplete = () => {
            database.close();
            resolve(records);
          };
          const failed = () => {
            database.close();
            reject(new Error("Recovery inspection failed"));
          };
          tx.onabort = failed;
          tx.onerror = failed;
        };
      }),
    { missingIsEmpty: allowMissing, databaseName: recoveryDatabaseName },
  );
