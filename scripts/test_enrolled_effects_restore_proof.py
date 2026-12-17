"""Регрессия выбранной формы post-restore строк, не вместо PostgreSQL Stand."""
from copy import deepcopy
import unittest

from enrolled_effects_restore_proof import B, SNAPSHOT, TARGET, VENUE, only_unrelated_effect


class RestoreImageTest(unittest.TestCase):
    def setUp(self):
        edge={"tenant_id":B,"venue_id":VENUE,"booking_id":TARGET,"snapshot_id":SNAPSHOT}
        self.before={
            "migo_booking.booking":[
                {"tenant_id":B,"holder_venue_id":None,"id":"fixture-ordinary","current_snapshot_id":"ordinary","state":"confirmed"},
                {"tenant_id":B,"holder_venue_id":VENUE,"id":TARGET,"current_snapshot_id":SNAPSHOT,"state":"held"},
            ],
            "migo_booking.allocation":[{**edge,"id":k,"state":"held"} for k in ("court","coach")],
            "migo_d4_confirm.receipt":[],
            "migo_d6b5_effect.audit_transition":[],
            "migo_d6b5_effect.outbox_event":[],
            "migo_d2_scope.venue_admission":[{"unchanged":"unrelated-scope"}],
        }
        self.after=deepcopy(self.before)
        self.after["migo_booking.booking"][1]["state"]="confirmed"
        for row in self.after["migo_booking.allocation"]:
            row["state"]="confirmed"
        for name in ("migo_d4_confirm.receipt","migo_d6b5_effect.audit_transition","migo_d6b5_effect.outbox_event"):
            self.after[name]=[edge.copy()]

    def test_enrolled_root_has_holder_venue_but_ordinary_root_can_be_unbound(self):
        only_unrelated_effect(self.before,self.after)

    def test_changes_outside_exact_pair_and_partial_effects_are_rejected(self):
        for name,index,column,value in (
            ("migo_booking.booking",0,"state","expired"),
            ("migo_booking.booking",1,"holder_venue_id","different-venue"),
            ("migo_booking.booking",1,"current_snapshot_id","different-snapshot"),
            ("migo_booking.allocation",1,"state","held"),
            ("migo_d6b5_effect.outbox_event",0,"snapshot_id","different-snapshot"),
        ):
            with self.subTest(table=name,index=index,column=column):
                drift=deepcopy(self.after)
                drift[name][index][column]=value
                with self.assertRaises(RuntimeError):
                    only_unrelated_effect(self.before,drift)
        self.after["migo_d6b5_effect.audit_transition"]=[]
        with self.assertRaises(RuntimeError):
            only_unrelated_effect(self.before,self.after)
