using System;
using GameNetcodeStuff;
using UnityEngine;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// On the head's <c>ScanNode</c> child (#1301), on every peer that has the head: names the dead
    /// player in the scan header once the head's tag says whose head it is. The template ships
    /// "Head"; a peer that learns the player's name later (a late joiner) rewrites it then, and the
    /// text is only rebuilt when the name changes (<see cref="BloodFXHeadBodyScan.NeedsRefresh"/>).
    /// </summary>
    internal sealed class BloodFXHeadBodyScanNode : MonoBehaviour
    {
        private static readonly Func<PlayerControllerB, string> UsernameOf = player => player.playerUsername;

        private BloodFXHeadBody _head;
        private ScanNodeProperties _properties;
        private string _appliedName;

        private void Awake()
        {
            _head = GetComponentInParent<BloodFXHeadBody>();
            _properties = GetComponent<ScanNodeProperties>();
        }

        private void Update()
        {
            if (_head == null || _properties == null || !_head.HasTag)
                return;

            StartOfRound round = StartOfRound.Instance;
            if (round == null)
                return;

            string name = BloodFXHeadBodyScan.NameAt(_head.Tag.Slot, round.allPlayerScripts, UsernameOf);
            if (!BloodFXHeadBodyScan.NeedsRefresh(_appliedName, name))
                return;

            _appliedName = name;
            _properties.headerText = BloodFXHeadBodyScan.Header(name);
        }
    }
}
