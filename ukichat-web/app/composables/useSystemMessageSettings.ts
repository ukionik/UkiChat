const overlayHideSystemMessages = ref(false)

export function useSystemMessageSettings() {
  return {
    overlayHideSystemMessages,
  }
}
