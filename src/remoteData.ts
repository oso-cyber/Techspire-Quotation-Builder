import type { AppData } from './domain'
import { requestAuthenticatedApi } from './apiClient'

export type RemoteDataSnapshot = {
  initialized: boolean
  counts: Record<string, number>
  data: AppData
}

export async function getRemoteDataSnapshot() {
  const snapshot = await requestAuthenticatedApi<RemoteDataSnapshot>('/api/data')
  if (
    typeof snapshot.initialized !== 'boolean'
    || !snapshot.data
    || !Array.isArray(snapshot.data.clients)
    || !Array.isArray(snapshot.data.catalogue)
    || !Array.isArray(snapshot.data.quotations)
    || !Array.isArray(snapshot.data.packages)
    || !Array.isArray(snapshot.data.templates)
    || !Array.isArray(snapshot.data.quoteTemplates)
    || !snapshot.data.settings
  ) {
    throw new Error('The API returned an invalid shared workspace.')
  }
  return snapshot
}

export async function saveRemoteRecord(entityType: string, id: string, item: unknown) {
  return requestAuthenticatedApi<void>(
    `/api/data/${encodeURIComponent(entityType)}/${encodeURIComponent(id)}`,
    'PUT',
    item,
  )
}

export async function saveRemoteCatalogue(items: AppData['catalogue']) {
  return requestAuthenticatedApi<void>('/api/data/catalogue', 'PUT', items)
}

export async function importRemoteData(data: AppData) {
  return requestAuthenticatedApi<void>('/api/data/import', 'POST', data)
}

export async function deleteRemoteQuoteTemplate(id: string) {
  return requestAuthenticatedApi<void>(
    `/api/data/quoteTemplates/${encodeURIComponent(id)}`,
    'DELETE',
  )
}
