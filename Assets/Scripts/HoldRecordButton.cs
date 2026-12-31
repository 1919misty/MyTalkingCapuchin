// HoldRecordButton.cs
// Put this on your UI Button (or any object with a collider/graphic) and drag the
// VoiceEchoController into 'controller'. Hold = record, release = pitched playback.
// Works with mouse, touch and VR pointers (anything that sends pointer down/up).

using UnityEngine;
using UnityEngine.EventSystems;

public class HoldRecordButton : MonoBehaviour, IPointerDownHandler, IPointerUpHandler
{
    public VoiceEchoController controller;
    bool held;

    public void OnPointerDown(PointerEventData eventData)
    {
        held = true;
        if (controller != null) controller.BeginHold();
    }

    public void OnPointerUp(PointerEventData eventData)
    {
        if (!held) return;
        held = false;
        if (controller != null) controller.EndHold();
    }

    void OnDisable()
    {
        if (held && controller != null) controller.EndHold();
        held = false;
    }
}
