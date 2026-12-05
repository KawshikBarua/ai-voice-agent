import { useState } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import { api } from '../api/client'
import { Chip, DangerButton, PillButton, statusTone } from './ui'

/**
 * What a booking says about itself and what can be done to it, shared by the Appointments list and
 * the Calendar's booking panel so a booking reads and behaves the same wherever it is opened.
 */

// Compact enough to sit three-across in a row, but not so short that it is a poor target for a
// thumb: the extra height only applies below sm, where the pointer is a finger.
export const rowAction = '!px-3 !py-2 !text-xs sm:!py-1.5'

/**
 * How closely the map placed a booking's address: 'street' or 'area' when it could not find the
 * door itself, null for an exact match or a booking with no location stored. Read from the JSON the
 * booking keeps beside the caller's own words; a row that cannot be read has nothing to add.
 */
export function locationPrecision(appointment) {
  try {
    return JSON.parse(appointment.serviceLocationJson ?? 'null')?.Precision ?? null
  } catch {
    return null
  }
}

/** The state of a booking, plus anything about it that someone has to act on. */
export function BookingChips({ a }) {
  return (
    <>
      {a.isEmergency && <Chip tone="red">Emergency</Chip>}
      {/* An address the AI took outside the coverage area: booked, but nobody has promised the
          caller it is going ahead. Someone has to ring back. */}
      {a.areaStatus === 'OutOfArea' && <Chip tone="cream">Confirm area</Chip>}
      {/* The map could not be reached, so nothing was checked. Rare, and worth knowing: the
          coverage rule quietly did not apply to this one. */}
      {a.areaStatus === 'Unverified' && <Chip tone="cream">Address unchecked</Chip>}
      {/* Booked on an address the map has never heard of. Someone has to confirm where the job
          actually is before anyone drives out. */}
      {a.areaStatus === 'NotFound' && <Chip tone="red">Address not found</Chip>}
      {/* Covered, but judged on the town or plaza because the door itself is not on the map: the
          caller's words are the address to go by, not the map's pin. */}
      {a.areaStatus === 'Covered' && locationPrecision(a) === 'area' && <Chip tone="cream">Approx. location</Chip>}
      <Chip tone={statusTone(a.status)}>{a.status}</Chip>
      <Chip tone={statusTone(a.paymentStatus)}>{a.paymentStatus}</Chip>
    </>
  )
}

/** The next steps a booking allows, in the order they happen. */
export function BookingActions({ a, busyId, onAction }) {
  const busy = (verb) => busyId === `${a.id}-${verb}`
  const step = (verb, label) => (
    <PillButton variant="outline" className={rowAction} disabled={busy(verb)} onClick={() => onAction(a.id, verb)}>
      {busy(verb) ? '…' : label}
    </PillButton>
  )
  return (
    <>
      {a.status === 'Scheduled' && step('confirm', 'Confirm')}
      {/* Payment can only be taken once the booking is confirmed */}
      {(a.status === 'Confirmed' || a.status === 'Completed') && a.paymentStatus !== 'Paid' && step('mark-paid', 'Mark paid')}
      {a.status === 'Confirmed' && step('complete', 'Complete')}
      {/* Cancelling tells nobody and cannot be taken back from this screen, so it takes a second tap. */}
      {(a.status === 'Scheduled' || a.status === 'Confirmed') && (
        <DangerButton
          className="!py-2 sm:!py-1.5"
          confirmLabel="Tap again to cancel"
          disabled={busy('cancel')}
          onConfirm={() => onAction(a.id, 'cancel')}
        >
          {busy('cancel') ? '…' : 'Cancel'}
        </DangerButton>
      )}
    </>
  )
}

/**
 * Runs one of a booking's steps (confirm, mark-paid, complete, cancel) and refreshes every screen
 * that counts bookings. `busyId` is `${id}-${verb}` while a step is in flight, which is what
 * BookingActions reads to show which button is working.
 */
export function useBookingAction() {
  const qc = useQueryClient()
  const [error, setError] = useState('')
  const [busyId, setBusyId] = useState(null)

  // Failures (a 403, say) are said out loud; swallowing them made the buttons look dead.
  const run = async (id, verb) => {
    setError('')
    setBusyId(`${id}-${verb}`)
    try {
      await api.post(`/appointments/${id}/${verb}`)
      qc.invalidateQueries({ queryKey: ['appointments'] })
      qc.invalidateQueries({ queryKey: ['dashboard'] })
      qc.invalidateQueries({ queryKey: ['sidebar-counts'] })
    } catch (err) {
      setError(
        err.response?.data?.message ??
        (err.response?.status === 403
          ? 'Your role does not permit this action.'
          : 'Action failed — please try again.'),
      )
    } finally {
      setBusyId(null)
    }
  }

  return { run, busyId, error, clearError: () => setError('') }
}
