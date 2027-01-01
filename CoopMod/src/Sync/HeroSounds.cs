using HandItems;
using Management;
using UnityEngine;

namespace SparkCoop.Sync
{
    /// <summary>
    /// Steps and swings of another player. The hero's animations call these at the right moment, as they do for the
    /// local hero. Every event in them needs a method here, also those that only matter in that player's own game.
    /// </summary>
    internal sealed class HeroSounds : MonoBehaviour
    {
        public Avatar Hero;
        private AudioClip _step;

        private void ArmorStep(int mode)
        {
            var anim = Hero.Anim.Animator;
            if (mode == 5 && Mathf.Abs(anim.GetFloat("Direction")) < 0.05f && Mathf.Abs(anim.GetFloat("Speed")) < 0.05f) return;
            var armor = Hero.Armor;
            bool naked = armor == SkillType.None;
            var sound = naked ? SoundManager.Instance.GetNakedStep(_step) : SoundManager.Instance.GetArmorStep(armor, _step);
            if (sound == null || !sound.Audio) return;
            _step = sound.Audio;
            float volume = sound.Volume * 0.45f;
            // As loud as the game makes the local hero.
            if ((Hero.Flags & (HeroFlags.Running | HeroFlags.Jumping)) != 0) volume *= armor == SkillType.ArmorHeavy ? 2f : armor == SkillType.ArmorMedium ? 1.75f : 1.5f;
            else if ((Hero.Flags & HeroFlags.Sneaking) != 0) volume *= armor == SkillType.ArmorHeavy ? 0.75f : armor == SkillType.ArmorMedium ? 0.65f : armor == SkillType.ArmorLight ? 0.55f : 0.45f;
            SoundManager.Instance.PlayEffect3D(sound, transform.position, volume);
        }

        private void AttackRightWeapon(int state) { if (state > 0) Swing(1); }
        private void AttackLeftWeapon(int state) { if (state > 0) Swing(2); }

        private void Swing(int slot)
        {
            var s = SoundManager.Instance;
            var sounds = Hero.Swings[slot] == Weight.Heavy ? s.MissedAttackHeavy : Hero.Swings[slot] == Weight.Medium ? s.MissedAttackMedium : s.MissedAttackLight;
            s.PlayEffect3D(sounds[Random.Range(0, sounds.Count)], Hero.Points[slot].position);
        }

        internal enum Weight : byte { Light, Medium, Heavy }
        public static Weight SwingOf(Weapon w) => !w || w.SkillType == SkillType.WeaponDaggers ? Weight.Light : w.WeaponHandType == WeaponHandType.TwoHand ? Weight.Heavy : Weight.Medium;

        private void DeployTrap() { }
        private void AddDarkness() { }
        private void PlayAudioDamage() { }
        private void ShowBottleInHand() { }
        private void OpenBottle() { }
        private void DrinkBottleEvent() { }
        private void HideBottleInHand() { }
        private void CloseBottle() { }
        private void TryBottleEvent() { }
        private void PlayCrowbarAudio() { }
        private void CrowbarCrackingCompletion() { }
        private void ThrowKnifeEvent() { }
        private void BlacksmithHit(int _) { }
        private void SetAttackDirection(int _) { }
        private void ReadyForNextAttack() { }
        private void ReleaseAttackState() { }
        private void ReleaseShadowStrike() { }
        private void DropHandItems() { }
        private void FallBackEvent() { }
        private void ReadyForJump(int _) { }
        private void GotUp() { }
        private void ClearWeaponBlood() { }
        private void TargetingAllowed() { }
        private void ReloadCrossbowEvent() { }
        private void PutCrossbowBoltEvent() { }
        private void ShootCrossbow() { }
        private void HideBookEvent() { }
        private void PlaySharpeningSound() { }
    }
}
