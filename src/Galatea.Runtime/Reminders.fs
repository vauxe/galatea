namespace Galatea.Runtime

module Reminders =
    let create = ReminderStore.create
    let cancel = ReminderStore.cancel
    let tryCommandResult = ReminderStore.tryCommandResult
    let openReminder = ReminderStore.openReminder
    let refresh = ReminderDelivery.refresh
    let deliver = ReminderDelivery.deliver
